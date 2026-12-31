using System.Collections.Concurrent;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine;

/// <summary>
/// Runs tasks for an engine on another computer. It connects to the engine's agent server, offers the task types
/// registered with it, runs what it's given, and reconnects by itself if the connection is lost.
/// </summary>
/// <remarks>
/// Tasks run in the agent's own process, or in a separate one if the agent's policy for the task type says
/// <see cref="WorkerKind.ChildProcess"/>. The server never sends code: only task types that the agent has, with
/// the same input and output types, are sent to it.
/// </remarks>
public sealed partial class TaskAgent
{
    private const int MaxWelcomeBytes = 64 * 1024;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FirstReconnectDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan WaitForCancelledTasks = TimeSpan.FromSeconds(30);

    // The server pings every heartbeat. A server that's gone without closing the connection would otherwise
    // leave the agent waiting forever.
    private const int ServerSilenceBeats = 3;

    private readonly ConcurrentDictionary<Guid, (CancellationTokenSource Cancellation, Task Execution)> _running = new();
    private readonly AgentOptions _options;
    private readonly TaskRegistry _registry;
    private readonly IServiceScopeFactory _scopes;
    private readonly JsonSerializerOptions _json;
    private readonly TimeSpan _gracePeriod;
    private readonly ChildProcessPool _processes;
    private readonly TimeProvider _time;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger<TaskAgent> _logger;
    private readonly IMachineProbe _probe;
    private MessageConnection? _connection;
    private TimeSpan? _serverGracePeriod;
    private volatile bool _draining;

    internal TaskAgent(
        AgentOptions options,
        TaskRegistry registry,
        IServiceScopeFactory scopes,
        TaskEngineOptions engineOptions,
        TimeProvider time,
        ILoggerFactory loggers,
        IMachineProbe? probe = null)
    {
        options.Validate();
        engineOptions.Validate();
        _options = options;
        _probe = probe ?? new MachineProbe();
        _registry = registry;
        _scopes = scopes;
        _json = engineOptions.WorkerProcesses.Json;
        _gracePeriod = engineOptions.CancellationGracePeriod;
        _processes = new ChildProcessPool(registry, engineOptions.WorkerProcesses, _gracePeriod, time, loggers);
        _time = time;
        _loggers = loggers;
        _logger = loggers.CreateLogger<TaskAgent>();
    }

    /// <summary>Whether it's connected to the server and accepted.</summary>
    public bool IsConnected => _connection is not null;

    /// <summary>How many tasks it's running now.</summary>
    public int Running => _running.Count;

    /// <summary>
    /// Connects and runs tasks until cancelled, reconnecting whenever the connection is lost, with growing
    /// pauses up to <see cref="AgentOptions.MaxReconnectDelay"/>.
    /// </summary>
    /// <param name="cancellationToken">Stops the agent. Running tasks are cancelled.</param>
    /// <returns>A task that completes when the agent has stopped.</returns>
    /// <exception cref="InvalidOperationException">
    /// The server rejected the agent, for example because its key is wrong; or this process is itself a worker of
    /// another agent or engine.
    /// </exception>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (WorkerProcess.IsCurrent)
        {
            // Otherwise its agent would start workers that start agents that start workers.
            throw new InvalidOperationException(
                "This process was started to execute tasks, so it can't be an agent. "
                + $"The application must check {nameof(WorkerProcess)}.{nameof(WorkerProcess.IsCurrent)} "
                + $"and call {nameof(WorkerProcess)}.{nameof(WorkerProcess.RunAsync)} before it starts anything else.");
        }

        try
        {
            await ConnectUntilStoppedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await _processes.StopAsync().ConfigureAwait(false);
        }
    }

    private async Task ConnectUntilStoppedAsync(CancellationToken cancellationToken)
    {
        var delay = FirstReconnectDelay;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (await ConnectAndServeAsync(cancellationToken).ConfigureAwait(false))
                {
                    delay = FirstReconnectDelay;
                }
            }
            catch (AgentRejectedException exception)
            {
                // Retrying can't help: the settings are wrong. Failing loudly gets them fixed.
                LogRejected(_options.Server, exception.Message);
                throw new InvalidOperationException($"The server rejected agent '{_options.AgentId}': {exception.Message}", exception);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (exception is IOException or SocketException or AuthenticationException
                or InvalidDataException or OperationCanceledException or ObjectDisposedException)
            {
                LogUnreachable(_options.Server, _options.Port, delay, exception.Message);
            }

            await Task.Delay(delay, _time, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _options.MaxReconnectDelay.Ticks));
        }

        await StopRunningAsync().ConfigureAwait(false);
    }

    /// <summary>Takes no more work, and waits until what's running has ended.</summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>A task that completes when nothing is running.</returns>
    public async Task DrainAsync(CancellationToken cancellationToken = default)
    {
        _draining = true;
        if (_connection is { } connection)
        {
            await connection.SendAsync(new AgentDrain(), CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        LogDraining(_running.Count);
        await Task.WhenAll(_running.Values.Select(r => r.Execution)).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One connection. Returns whether it got as far as being accepted.</summary>
    private async Task<bool> ConnectAndServeAsync(CancellationToken cancellationToken)
    {
        using var tcp = new TcpClient { NoDelay = true };
        using (var connecting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            connecting.CancelAfter(ConnectTimeout);
            await tcp.ConnectAsync(_options.Server, _options.Port, connecting.Token).ConfigureAwait(false);
        }

        var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
        var connection = new MessageConnection(ssl) { MaxReadBytes = MaxWelcomeBytes };
        await using (connection.ConfigureAwait(false))
        {
            TimeSpan heartbeat;
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                handshake.CancelAfter(ConnectTimeout);
                var expected = AgentCertificates.Normalize(_options.ServerFingerprint);
                string? actual = null;
                try
                {
                    await ssl.AuthenticateAsClientAsync(
                        new SslClientAuthenticationOptions
                        {
                            TargetHost = _options.Server,
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,

                            // The fingerprint decides, not who issued the certificate or what name it has.
                            RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                                certificate is not null
                                && (actual = AgentCertificates.Normalize(AgentCertificates.Fingerprint(certificate))) == expected,
                        },
                        handshake.Token).ConfigureAwait(false);
                }
                catch (AuthenticationException) when (actual is not null && actual != expected)
                {
                    LogWrongServer(_options.Server, actual);
                    throw;
                }

                await connection.SendAsync(new AgentHello(
                    AgentHello.CurrentVersion,
                    _options.AgentId,
                    _options.Key,
                    Environment.MachineName,
                    _options.Slots,
                    [.. _options.Tags],
                    [.. _registry.Descriptors.Select(TaskSignature.Of)],
                    _probe.Capabilities()), CancellationToken.None).ConfigureAwait(false);

                switch (await connection.ReadAsync(handshake.Token).ConfigureAwait(false))
                {
                    case AgentWelcome welcome:
                        LogConnected(_options.Server, welcome.Server, _options.Slots, _registry.Descriptors.Count);
                        _serverGracePeriod = welcome.GracePeriod;
                        heartbeat = welcome.HeartbeatInterval > TimeSpan.Zero ? welcome.HeartbeatInterval : TimeSpan.FromSeconds(5);
                        break;
                    case AgentRejected rejected:
                        throw new AgentRejectedException(rejected.Reason);
                    case null:
                        throw new IOException("The server closed the connection.");
                    case var other:
                        throw new InvalidDataException($"The server sent {other.GetType().Name} first.");
                }
            }

            connection.MaxReadBytes = MessageConnection.MaxMessageBytes;
            _connection = connection;
            using var serving = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var watching = WatchServerAsync(connection, heartbeat, serving);
            try
            {
                if (_draining)
                {
                    await connection.SendAsync(new AgentDrain(), CancellationToken.None).ConfigureAwait(false);
                }

                await ServeAsync(connection, serving.Token).ConfigureAwait(false);
                LogDisconnected(_options.Server, "The server closed the connection.");
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or ObjectDisposedException)
            {
                LogDisconnected(_options.Server, exception.Message);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                LogDisconnected(_options.Server, $"It sent nothing for {heartbeat * ServerSilenceBeats:g}.");
            }
            finally
            {
                _connection = null;
                await serving.CancelAsync().ConfigureAwait(false);
                await watching.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (cancellationToken.IsCancellationRequested && !_running.IsEmpty)
                {
                    // Before the cancelled tasks report back, so the server doesn't send their retries here.
                    await connection.SendAsync(new AgentDrain(), CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }

                // The server counts them as lost, and may run them elsewhere.
                await StopRunningAsync().ConfigureAwait(false);
            }

            return true;
        }
    }

    /// <summary>Gives up on the connection if the server has been silent for several heartbeats.</summary>
    private async Task WatchServerAsync(MessageConnection connection, TimeSpan heartbeat, CancellationTokenSource serving)
    {
        var seen = connection.Activity;
        var seenAt = _time.GetUtcNow();
        while (!serving.IsCancellationRequested)
        {
            await Task.Delay(heartbeat, _time, serving.Token).ConfigureAwait(false);
            var now = _time.GetUtcNow();
            if (connection.Activity != seen)
            {
                (seen, seenAt) = (connection.Activity, now);
            }
            else if (now - seenAt >= heartbeat * ServerSilenceBeats)
            {
                await serving.CancelAsync().ConfigureAwait(false);
                return;
            }
        }
    }

    private async Task ServeAsync(MessageConnection connection, CancellationToken cancellationToken)
    {
        while (await connection.ReadAsync(cancellationToken).ConfigureAwait(false) is { } message)
        {
            switch (message)
            {
                case RunTask task:
                    Start(connection, task);
                    break;

                case CancelTask cancel:
                    if (cancel.LeaseId is { } lease && _running.TryGetValue(lease, out var running))
                    {
                        _ = running.Cancellation.CancelAsync();
                    }

                    break;

                case Ping:
                    var (busy, free) = _probe.Load();
                    Send(connection, new Pong(busy, free, _running.Count));
                    break;

                case Shutdown:
                    break;

                default:
                    throw new InvalidDataException($"A server doesn't send {message.GetType().Name} messages.");
            }
        }
    }

    private void Start(MessageConnection connection, RunTask task)
    {
        var lease = task.LeaseId ?? throw new InvalidDataException("A task came without a lease.");
        var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource();
        var execution = Task.Run(async () =>
        {
            await started.Task.ConfigureAwait(false);
            var startedAt = _time.GetTimestamp();
            TaskEnded ended;
            try
            {
                ended = _running.Count > _options.Slots
                    ? Ended(task, TaskRunState.Failed, new InvalidOperationException($"Agent '{_options.AgentId}' has no free slot."))
                    : _registry.TryGet(task.Run.TaskType, out var descriptor) && descriptor.Policy.Worker == WorkerKind.ChildProcess
                        ? await ExecuteInProcessAsync(connection, task, cancellation.Token).ConfigureAwait(false)
                        : await ExecuteAsync(connection, task, cancellation.Token).ConfigureAwait(false);
            }
            finally
            {
                _running.TryRemove(lease, out _);
                cancellation.Dispose();
            }

            var elapsed = _time.GetElapsedTime(startedAt);
            if (ended.State is TaskRunState.Succeeded or TaskRunState.Cancelled or TaskRunState.CannotExecute)
            {
                LogTaskEnded(task.Run.TaskType, task.Run.RunId, ended.State, elapsed);
            }
            else
            {
                LogTaskFailed(task.Run.TaskType, task.Run.RunId, ended.State, elapsed, ended.Error?.Message);
            }

            try
            {
                await connection.SendAsync(ended).ConfigureAwait(false);
            }
            catch (InvalidDataException exception)
            {
                // The output was too large to send.
                await connection.SendAsync(Ended(task, TaskRunState.Failed, exception)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                // The connection is gone, and the server has counted the task as lost.
            }
        });
        _running[lease] = (cancellation, execution);
        started.SetResult();
    }

    /// <summary>Executes a task in a process of its own, so that a crash or a kill ends only that task.</summary>
    private async Task<TaskEnded> ExecuteInProcessAsync(MessageConnection connection, RunTask task, CancellationToken cancellationToken)
    {
        var run = task.Run;

        // Not later than the server stops waiting, or it would count the task as still running.
        var grace = _serverGracePeriod is { } server && server < _gracePeriod ? server : _gracePeriod;
        try
        {
            var ended = await _processes.ExecuteAsync(
                task with { LeaseId = null },
                () =>
                {
                    LogTaskStarted(run.TaskType, run.RunId, run.StepId ?? "none", run.Attempt);
                    Send(connection, new TaskStarted(run.RunId, task.LeaseId, CanKill: true));
                },
                grace,
                cancellationToken).ConfigureAwait(false);
            return ended with { LeaseId = task.LeaseId };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new TaskEnded(run.RunId, TaskRunState.Cancelled, LeaseId: task.LeaseId);
        }
        catch (Exception exception)
        {
            return Ended(task, exception is WorkerLostException ? TaskRunState.WorkerLost : TaskRunState.Failed, exception);
        }
    }

    private async Task<TaskEnded> ExecuteAsync(MessageConnection connection, RunTask task, CancellationToken cancellationToken)
    {
        var run = task.Run;
        try
        {
            var descriptor = _registry.Get(run.TaskType);
            var logger = _loggers.CreateLogger(descriptor.ImplementationType);
            using var logScope = logger.BeginScope(run.LogProperties());
            var (executed, output) = await TaskInvoker.InvokeAsync(
                _scopes,
                descriptor,
                new TaskContext(run, logger),
                () => task.Input.Deserialize(descriptor.InputType, _json),
                () =>
                {
                    LogTaskStarted(run.TaskType, run.RunId, run.StepId ?? "none", run.Attempt);
                    return connection.SendAsync(new TaskStarted(run.RunId, task.LeaseId));
                },
                cancellationToken).ConfigureAwait(false);
            return executed
                ? new TaskEnded(
                    run.RunId,
                    TaskRunState.Succeeded,
                    JsonSerializer.SerializeToElement(output, descriptor.OutputType, _json),
                    LeaseId: task.LeaseId)
                : new TaskEnded(run.RunId, TaskRunState.CannotExecute, LeaseId: task.LeaseId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new TaskEnded(run.RunId, TaskRunState.Cancelled, LeaseId: task.LeaseId);
        }
        catch (Exception exception)
        {
            return Ended(task, exception is OutOfMemoryException ? TaskRunState.OutOfMemory : TaskRunState.Failed, exception);
        }
    }

    private TaskEnded Ended(RunTask task, TaskRunState state, Exception exception) => new(
        task.Run.RunId,
        state,
        Error: new TaskError(
            exception.GetType().ToString(),
            exception.Message,
            exception.ToString(),
            exception is not WorkerLostException { IsSafeToRetry: false }
                && (!_registry.TryGet(task.Run.TaskType, out var descriptor)
                    || descriptor.Policy.IsWorthRetrying(exception, task.Run.RunId, task.Run.TaskType, _logger))),
        LeaseId: task.LeaseId);

    private static void Send(MessageConnection connection, WorkerMessage message) =>
        _ = connection.SendAsync(message).ContinueWith(
            t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);

    /// <summary>Cancels what's running and waits a while for it to end.</summary>
    private async Task StopRunningAsync()
    {
        var running = _running.Values.ToArray();
        if (running.Length == 0)
        {
            return;
        }

        foreach (var (cancellation, _) in running)
        {
            try
            {
                await cancellation.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // It ended meanwhile.
            }
        }

        try
        {
            await Task.WhenAll(running.Select(r => r.Execution)).WaitAsync(WaitForCancelledTasks, _time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LogStillRunning(_running.Count, WaitForCancelledTasks);
        }
    }

    [LoggerMessage(EventId = 60, Level = LogLevel.Information, Message = "Connected to {Server} ({ServerMachine}) with {Slots} slot(s) and {TaskTypes} task type(s).")]
    private partial void LogConnected(string server, string serverMachine, int slots, int taskTypes);

    [LoggerMessage(EventId = 61, Level = LogLevel.Warning, Message = "Disconnected from {Server}: {Reason}")]
    private partial void LogDisconnected(string server, string reason);

    [LoggerMessage(EventId = 62, Level = LogLevel.Warning, Message = "Can't reach the server {Server}:{Port}; trying again in {Delay}. {Reason}")]
    private partial void LogUnreachable(string server, int port, TimeSpan delay, string reason);

    [LoggerMessage(EventId = 63, Level = LogLevel.Critical, Message = "The server {Server} rejected this agent: {Reason}")]
    private partial void LogRejected(string server, string reason);

    [LoggerMessage(EventId = 64, Level = LogLevel.Error, Message = "The server {Server} has a certificate with fingerprint {Fingerprint}, which isn't the one this agent expects. It doesn't connect.")]
    private partial void LogWrongServer(string server, string fingerprint);

    [LoggerMessage(EventId = 65, Level = LogLevel.Information, Message = "Draining: no more work is taken, and {Running} task(s) are finishing.")]
    private partial void LogDraining(int running);

    [LoggerMessage(EventId = 66, Level = LogLevel.Error, Message = "{Count} task(s) still run {Wait} after they were cancelled.")]
    private partial void LogStillRunning(int count, TimeSpan wait);

    [LoggerMessage(EventId = 67, Level = LogLevel.Information, Message = "Started {TaskType} for run {RunId} (step {StepId}, attempt {Attempt}).")]
    private partial void LogTaskStarted(string taskType, Guid runId, string stepId, int attempt);

    [LoggerMessage(EventId = 68, Level = LogLevel.Information, Message = "{TaskType} for run {RunId} ended as {State} after {Elapsed}.")]
    private partial void LogTaskEnded(string taskType, Guid runId, TaskRunState state, TimeSpan elapsed);

    [LoggerMessage(EventId = 69, Level = LogLevel.Warning, Message = "{TaskType} for run {RunId} ended as {State} after {Elapsed}: {Error}")]
    private partial void LogTaskFailed(string taskType, Guid runId, TaskRunState state, TimeSpan elapsed, string? error);

    private sealed class AgentRejectedException(string reason) : Exception(reason);
}
