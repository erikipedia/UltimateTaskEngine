using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine;

/// <summary>The engine's side of one worker process: starts it, talks to it, watches it and kills it.</summary>
internal sealed partial class ChildProcess
{
    /// <summary>How long the operating system gets to end a process that was killed.</summary>
    public static readonly TimeSpan KillAllowance = TimeSpan.FromSeconds(5);

    private const int ErrorLinesKept = 20;
    private const int HeadingsKept = 5;

    private readonly Process _process;
    private readonly Action<Process> _endProcess;
    private readonly NamedPipeServerStream _pipe;
    private readonly MessageConnection _connection;
    private readonly TimeProvider _time;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _logger;
    private readonly int _id;
    private readonly Lock _gate = new();
    private readonly Queue<string> _errorLines = new();
    private readonly Queue<string> _errorHeadings = new();
    private readonly Task _output;
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Execution? _current;
    private WorkerLostException? _lost;
    private string? _killReason;
    private volatile bool _isGone;
    private volatile bool _expectedToEnd;

    private ChildProcess(Process process, Action<Process> endProcess, NamedPipeServerStream pipe, TimeProvider time, ILoggerFactory loggers)
    {
        _process = process;
        _endProcess = endProcess;
        _pipe = pipe;
        _connection = new MessageConnection(pipe);
        _time = time;
        _loggers = loggers;
        _logger = loggers.CreateLogger<ChildProcess>();
        _id = process.Id;
        process.StandardInput.Close();
        _output = Task.WhenAll(ReadLinesAsync(process.StandardOutput, keep: false), ReadLinesAsync(process.StandardError, keep: true));
    }

    /// <summary>Completes when the process is gone.</summary>
    public Task Ended => _ended.Task;

    /// <summary>How many tasks it has been given.</summary>
    public int TaskCount { get; private set; }

    /// <summary>Starts a process and waits until it's ready for work.</summary>
    /// <exception cref="WorkerLostException">It didn't start, or it can't do this engine's work.</exception>
    public static async Task<ChildProcess> StartAsync(
        WorkerProcessOptions options,
        IEnumerable<TaskSignature> needed,
        TimeProvider time,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var (fileName, arguments) = options.GetCommand();
        var pipeName = $"ute-{Guid.NewGuid():N}";
        var start = new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment[WorkerProcess.PipeVariable] = pipeName;
        if (options.MemoryLimit is { } limit)
        {
            start.Environment["DOTNET_GCHeapHardLimit"] = limit.ToString("X", CultureInfo.InvariantCulture);
        }

        var pipe = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        ChildProcess child;
        try
        {
            child = new ChildProcess(Process.Start(start)!, options.EndProcess, pipe, time, loggers);
        }
        catch (Exception exception) when (exception is Win32Exception or IOException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new WorkerLostException($"The worker process '{fileName}' couldn't be started. {exception.Message}", null, exception);
        }

        try
        {
            await child.ConnectAsync(options.StartTimeout, needed, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            child._expectedToEnd = true;
            child.Kill("It never became ready for work.");
            await child.EndAsync().ConfigureAwait(false);
            if (exception is OperationCanceledException)
            {
                throw;
            }

            throw new WorkerLostException(
                $"The worker process '{fileName}' didn't become ready for work. {exception.Message}{child.LastErrors()}", null, exception);
        }

        child.LogStarted(child._id);
        _ = child.ListenAsync();
        _ = child.WatchAsync(options.HealthCheckInterval, options.MaxMissedHealthChecks);
        return child;
    }

    /// <summary>Executes one task. If it doesn't end within the grace period after cancellation, kills the process.</summary>
    /// <exception cref="WorkerLostException">The process ended first.</exception>
    /// <exception cref="OperationCanceledException">The process was killed because of the cancellation.</exception>
    public async Task<TaskEnded> ExecuteAsync(
        RunTask task, Action onStarted, TimeSpan gracePeriod, CancellationToken cancellationToken)
    {
        var execution = new Execution(task.Run, onStarted);
        lock (_gate)
        {
            if (_lost is not null)
            {
                throw _lost;
            }

            _current = execution;
            TaskCount++;
        }

        var sending = _connection.SendAsync(task, CancellationToken.None);
        if (sending.Exception?.InnerException is InvalidDataException)
        {
            // Too large, so nothing was sent.
            await sending.ConfigureAwait(false);
        }

        Observe(sending);
        try
        {
            return await execution.Ended.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Observe(_connection.SendAsync(new CancelTask(task.Run.RunId), CancellationToken.None));
        }

        try
        {
            return await execution.Ended.Task.WaitAsync(gracePeriod, _time, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LogKilling(_id, task.Run.RunId, task.Run.TaskType, gracePeriod);
            _expectedToEnd = true;
            Kill("Its task ignored cancellation.");

            // A retry must not start while this one might still be doing something.
            await Ended.WaitAsync(KillAllowance, CancellationToken.None)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!_isGone)
            {
                LogStillThere(_id, task.Run.RunId, task.Run.TaskType);
                throw new WorkerLostException(
                    $"The task ignored cancellation, and its process {_id} couldn't be ended. It may still be running, so it isn't tried again.")
                {
                    IsSafeToRetry = false,
                };
            }

            throw new OperationCanceledException("The task ignored cancellation, so its process was killed.", cancellationToken);
        }
    }

    /// <summary>Asks an idle process to end, and kills it if it doesn't in time.</summary>
    public async Task StopAsync(TimeSpan gracePeriod)
    {
        if (Ended.IsCompleted)
        {
            return;
        }

        _expectedToEnd = true;
        Observe(_connection.SendAsync(new Shutdown()));
        await Ended.WaitAsync(gracePeriod, _time, CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!Ended.IsCompleted)
        {
            Kill("It didn't end when asked to.");
            await Ended.WaitAsync(KillAllowance, CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>Ends the process and everything it started. The first reason is the one that's reported.</summary>
    private void Kill(string reason)
    {
        Interlocked.CompareExchange(ref _killReason, reason, null);
        try
        {
            _endProcess(_process);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or AggregateException)
        {
            // Usually it had already ended.
            LogKillFailed(_id, exception.Message);
        }
    }

    private async Task ConnectAsync(TimeSpan limit, IEnumerable<TaskSignature> needed, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(limit, _time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var greeting = GreetAsync(either.Token);
        var exit = _process.WaitForExitAsync(either.Token);
        if (await Task.WhenAny(greeting, exit).ConfigureAwait(false) == exit && exit.IsCompletedSuccessfully)
        {
            await either.CancelAsync().ConfigureAwait(false);
            await ((Task)greeting).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw new InvalidOperationException(
                $"It ended with exit code {_process.ExitCode}. The program must check {nameof(WorkerProcess)}.{nameof(WorkerProcess.IsCurrent)} "
                + $"and call {nameof(WorkerProcess)}.{nameof(WorkerProcess.RunAsync)} before it starts anything else.");
        }

        WorkerReady ready;
        try
        {
            ready = await greeting.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"It didn't call {nameof(WorkerProcess)}.{nameof(WorkerProcess.RunAsync)} within {limit}.");
        }

        if (ready.ProtocolVersion != WorkerReady.CurrentVersion)
        {
            throw new InvalidOperationException(
                $"It speaks version {ready.ProtocolVersion} of the protocol, and this engine speaks {WorkerReady.CurrentVersion}.");
        }

        var missing = needed.Except(ready.TaskTypes).Select(t => $"'{t.Name}'").ToArray();
        if (missing.Length > 0)
        {
            throw new InvalidOperationException(
                $"Its task types are missing or different from the engine's: {string.Join(", ", missing)}. "
                + "Names, input and output types, and whether RetryWhen is set must be the same.");
        }
    }

    private async Task<WorkerReady> GreetAsync(CancellationToken cancellationToken)
    {
        await _pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await _connection.ReadAsync(cancellationToken).ConfigureAwait(false) as WorkerReady
            ?? throw new InvalidDataException("Its first message wasn't a greeting.");
    }

    /// <summary>Handles messages until the process is gone.</summary>
    private async Task ListenAsync()
    {
        var router = new MessageRouter()
            .On<TaskStarted>(message => Current(message.RunId).OnStarted())
            .On<TaskEnded>(message => Current(message.RunId).Ended.TrySetResult(message))
            .On<WorkerLog>(WriteLog)
            .On<Pong>(_ => { });
        try
        {
            while (await _connection.ReadAsync().ConfigureAwait(false) is { } message)
            {
                router.Handle(message);
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // The connection broke, which is how an ending process looks from here.
        }
        catch (Exception exception)
        {
            Kill($"It sent something unexpected. {exception.Message}");
        }

        await EndAsync().ConfigureAwait(false);
    }

    /// <summary>Makes sure the process is gone, and tells whoever is waiting for it.</summary>
    private async Task EndAsync()
    {
        // The pipe closes just before the process ends. Waiting for it gives the real exit code.
        if (!await ExitsWithinAsync(KillAllowance).ConfigureAwait(false))
        {
            Kill("It closed its connection but kept running.");
            await ExitsWithinAsync(KillAllowance).ConfigureAwait(false);
        }

        _isGone = _process.HasExited;

        // Its last words. Not waited for long: programs it started may still hold its output open.
        await _output.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        int? exitCode = _killReason is null && _isGone ? _process.ExitCode : null;
        var lost = new WorkerLostException(
            (!_isGone
                ? $"The worker process {_id} couldn't be ended. Its task may still be running, so it isn't tried again. {_killReason}"
                : _killReason is null
                    ? $"The worker process ended unexpectedly with exit code {exitCode}."
                    : $"The worker process was killed. {_killReason}") + LastErrors(),
            exitCode)
        {
            IsSafeToRetry = _isGone,
        };
        Execution? current;
        lock (_gate)
        {
            _lost = lost;
            current = _current;
        }

        if (_expectedToEnd)
        {
            LogEnded(_id);
        }
        else
        {
            LogLost(_id, lost.Message);
        }

        await _connection.DisposeAsync().ConfigureAwait(false);
        _process.Dispose();
        _ended.TrySetResult();
        current?.Ended.TrySetException(lost);
    }

    private async Task<bool> ExitsWithinAsync(TimeSpan limit)
    {
        using var deadline = new CancellationTokenSource(limit);
        await _process.WaitForExitAsync(deadline.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return _process.HasExited;
    }

    /// <summary>Checks for signs of life until the process is gone.</summary>
    private async Task WatchAsync(TimeSpan interval, int maxMissed)
    {
        var missed = 0;
        var seen = _connection.Activity;
        while (!Ended.IsCompleted)
        {
            Observe(_connection.SendAsync(new Ping()));
            await Ended.WaitAsync(interval, _time, CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            // Counts checks rather than time, so a computer that wakes from sleep doesn't kill its workers.
            var activity = _connection.Activity;
            missed = activity == seen ? missed + 1 : 0;
            seen = activity;
            if (missed >= maxMissed && !Ended.IsCompleted)
            {
                Kill($"It didn't answer {missed} health checks in a row.");
                return;
            }
        }
    }

    private Execution Current(Guid runId)
    {
        lock (_gate)
        {
            return _current is { } current && current.Run.RunId == runId
                ? current
                : throw new InvalidDataException($"The message is about run {runId}, which isn't running here.");
        }
    }

    private void WriteLog(WorkerLog entry)
    {
        RunInfo? run;
        lock (_gate)
        {
            run = _current?.Ended.Task.IsCompleted == false ? _current.Run : null;
        }

        var properties = run?.LogProperties() ?? [];
        properties["WorkerProcessId"] = _id;
        var logger = _loggers.CreateLogger(entry.Category);
        using var scope = logger.BeginScope(properties);
        logger.Log(entry.Level, default, entry.Message, null, static (message, _) => message);
    }

    private async Task ReadLinesAsync(StreamReader reader, bool keep)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                LogOutput(_id, line);
                if (keep)
                {
                    lock (_errorLines)
                    {
                        _errorLines.Enqueue(line);
                        if (_errorLines.Count > ErrorLinesKept)
                        {
                            KeepHeading(_errorLines.Dequeue());
                        }
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException)
        {
            // The process is gone.
        }
    }

    /// <summary>
    /// A crash says what happened first, and then where, in a stack trace that can be longer than what's kept. Its lines are
    /// indented, so the last ones that aren't are kept as well.
    /// </summary>
    private void KeepHeading(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || char.IsWhiteSpace(line[0]))
        {
            return;
        }

        _errorHeadings.Enqueue(line);
        if (_errorHeadings.Count > HeadingsKept)
        {
            _errorHeadings.Dequeue();
        }
    }

    private string LastErrors()
    {
        lock (_errorLines)
        {
            return _errorLines.Count == 0
                ? string.Empty
                : $" The last lines of its error output:{Environment.NewLine}{string.Join(Environment.NewLine, _errorHeadings.Concat(_errorLines))}";
        }
    }

    /// <summary>Notes it if sending fails. Nothing else is needed: the connection broke, and listening notices that too.</summary>
    private void Observe(Task sending) => sending.ContinueWith(
        failed => LogSendFailed(_id, failed.Exception!.InnerException!.Message),
        CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted,
        TaskScheduler.Default);

    [LoggerMessage(EventId = 30, Level = LogLevel.Information, Message = "Worker process {ProcessId} started.")]
    private partial void LogStarted(int processId);

    [LoggerMessage(EventId = 31, Level = LogLevel.Information, Message = "Worker process {ProcessId} ended.")]
    private partial void LogEnded(int processId);

    [LoggerMessage(EventId = 32, Level = LogLevel.Error, Message = "Worker process {ProcessId} was lost. {Reason}")]
    private partial void LogLost(int processId, string reason);

    [LoggerMessage(EventId = 33, Level = LogLevel.Warning, Message = "Killing worker process {ProcessId}, because run {RunId} ({TaskType}) ignored cancellation for {GracePeriod}.")]
    private partial void LogKilling(int processId, Guid runId, string taskType, TimeSpan gracePeriod);

    [LoggerMessage(EventId = 37, Level = LogLevel.Critical, Message = "Worker process {ProcessId} couldn't be ended and may still be executing run {RunId} ({TaskType}). End it by hand.")]
    private partial void LogStillThere(int processId, Guid runId, string taskType);

    [LoggerMessage(EventId = 34, Level = LogLevel.Debug, Message = "Worker process {ProcessId} couldn't be killed. {Reason}")]
    private partial void LogKillFailed(int processId, string reason);

    [LoggerMessage(EventId = 35, Level = LogLevel.Debug, Message = "Worker process {ProcessId} wrote: {Line}")]
    private partial void LogOutput(int processId, string line);

    [LoggerMessage(EventId = 36, Level = LogLevel.Debug, Message = "A message to worker process {ProcessId} couldn't be sent. {Reason}")]
    private partial void LogSendFailed(int processId, string reason);

    private sealed record Execution(RunInfo Run, Action OnStarted)
    {
        public TaskCompletionSource<TaskEnded> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
