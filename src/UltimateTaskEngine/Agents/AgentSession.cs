using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine;

/// <summary>
/// One connected agent, as the server sees it: what it can run, the runs it has under lease, and whether it's
/// still there. If it's lost, every run it has ends as <see cref="TaskRunState.WorkerLost"/>.
/// </summary>
internal sealed partial class AgentSession
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Execution> _leases = [];
    private readonly AgentServer _server;
    private readonly AgentHello _hello;
    private readonly MessageConnection _connection;
    private readonly string _address;
    private readonly HashSet<TaskSignature> _usable;
    private readonly HashSet<string> _tags;
    private readonly DateTimeOffset _connectedAt;
    private readonly CancellationTokenSource _closed = new();
    private readonly ILogger _logger;
    private bool _draining;
    private WorkerLostException? _lost;
    private AgentLoad? _load;

    public AgentSession(AgentServer server, AgentHello hello, MessageConnection connection, string address, TaskRegistry registry)
    {
        _server = server;
        _hello = hello;
        _connection = connection;
        _address = address;
        _connectedAt = server.Time.GetUtcNow();
        _logger = server.Logger;

        // Only types whose name, input and output match exactly; the server never sends code.
        var offered = hello.TaskTypes.ToHashSet();
        _usable = [.. registry.Descriptors.Select(TaskSignature.Of).Where(offered.Contains)];
        // It comes from another computer, so it can be null.
        // ReSharper disable once NullCoalescingConditionIsAlwaysNotNullAccordingToAPIContract
        _tags = new HashSet<string>(hello.Tags ?? [], StringComparer.OrdinalIgnoreCase);
    }

    public string AgentId => _hello.AgentId;

    public int TaskTypeCount => _usable.Count;

    public string? LostReason => _lost?.Message;

    /// <summary>Whether it asked for no more work and had nothing running when it went: a normal shutdown.</summary>
    public bool LeftCleanly { get; private set; }

    /// <summary>Free slots. None while it drains or once it's lost.</summary>
    public int Free
    {
        get
        {
            lock (_gate)
            {
                return _lost is not null || _draining ? 0 : _hello.Slots - _leases.Count;
            }
        }
    }

    /// <summary>What its computer has, if the agent said.</summary>
    public AgentCapabilities? Capabilities => _hello.Capabilities;

    /// <summary>How busy its computer was at the last heartbeat, if the agent said.</summary>
    public AgentLoad? Load
    {
        get
        {
            lock (_gate)
            {
                return _load;
            }
        }
    }

    /// <summary>When it was last given a run, counted in assignments. Only changed under the server's lock.</summary>
    public long LastAssigned { get; set; }

    public bool CanRun(TaskSignature signature, IReadOnlyCollection<string> tags) =>
        _usable.Contains(signature) && tags.All(_tags.Contains);

    public AgentInfo Info(IReadOnlyDictionary<string, TimeSpan> typicalDurations)
    {
        lock (_gate)
        {
            return new AgentInfo(
                _hello.AgentId,
                _hello.Machine,
                _address,
                _hello.Slots,
                _leases.Count,
                _draining,
                [.. _tags],
                [.. _usable.Select(s => s.Name).Order(StringComparer.Ordinal)],
                _connectedAt,
                _hello.Capabilities,
                _load,
                typicalDurations);
        }
    }

    /// <summary>Holds a slot for a run that's about to be sent. Called by the server while it decides.</summary>
    public void Reserve(Guid lease)
    {
        lock (_gate)
        {
            _leases.Add(lease, new Execution());
        }
    }

    /// <summary>Gives a slot back that was reserved but not used.</summary>
    public void Release(Guid lease)
    {
        lock (_gate)
        {
            _leases.Remove(lease);
        }

        _server.Match();
    }

    /// <summary>
    /// Sends a run under its lease and waits for it to end. If cancelled, asks the agent to cancel it and waits
    /// up to the grace period. Returns null if the agent didn't confirm in time; the slot stays taken until it does.
    /// </summary>
    /// <exception cref="WorkerLostException">The agent was lost.</exception>
    public async Task<TaskEnded?> ExecuteAsync(Guid lease, RunTask task, Action onStarted, CancellationToken cancellationToken)
    {
        Execution execution;
        lock (_gate)
        {
            if (_lost is not null || !_leases.TryGetValue(lease, out execution!))
            {
                _leases.Remove(lease);
                throw _lost ?? new WorkerLostException($"Agent '{AgentId}' no longer holds the lease.");
            }

            execution.OnStarted = onStarted;
            execution.TaskType = task.Run.TaskType;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            Release(lease);
            cancellationToken.ThrowIfCancellationRequested();
        }

        // Not waited for by itself, because a large input can take long and the run may be cancelled meanwhile.
        _ = SendRunAsync(task, lease, execution, cancellationToken);
        try
        {
            return await execution.Ended.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            execution.CancelRequested = true;

            // Goes after the run itself, if that's still being sent.
            Observe(_connection.SendAsync(new CancelTask(task.Run.RunId, lease), CancellationToken.None));
        }

        // An agent that can kill the task does so after the grace period, which takes a moment longer.
        var limit = _server.GracePeriod + (execution.CanKill ? ChildProcess.KillAllowance : TimeSpan.Zero);
        try
        {
            return await execution.Ended.Task.WaitAsync(limit, _server.Time, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LogCancelIgnored(AgentId, task.Run.RunId, task.Run.TaskType, limit);
            return null;
        }
    }

    /// <summary>Sends a run. If that fails, the run ends.</summary>
    private async Task SendRunAsync(RunTask task, Guid lease, Execution execution, CancellationToken cancellationToken)
    {
        try
        {
            await _connection.SendAsync(task, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            Lose($"Sending to it failed: {exception.Message}");
        }
        catch (Exception exception)
        {
            // Too large, or cancelled in time. Nothing was sent, so the agent doesn't have it.
            execution.Ended.TrySetException(exception);
            Release(lease);
        }
    }

    /// <summary>Reads the agent's messages until it disconnects, checking all the while that it's still there.</summary>
    public async Task RunAsync(CancellationToken stopping)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, _closed.Token);
        var heartbeat = HeartbeatAsync(linked.Token);
        try
        {
            while (await _connection.ReadAsync(linked.Token).ConfigureAwait(false) is { } message)
            {
                switch (message)
                {
                    case TaskStarted started:
                        Find(started.LeaseId)?.Start(_server.Time.GetTimestamp(), started.CanKill);
                        break;

                    case TaskEnded ended:
                        End(ended);
                        break;

                    case Pong pong:
                        if (pong.Running is { } running)
                        {
                            lock (_gate)
                            {
                                _load = new AgentLoad(pong.CpuBusy, pong.FreeMemoryBytes, running, _server.Time.GetUtcNow());
                            }
                        }

                        break;

                    case AgentDrain:
                        lock (_gate)
                        {
                            _draining = true;
                        }

                        LogDraining(AgentId);
                        break;

                    default:
                        throw new InvalidDataException($"An agent doesn't send {message.GetType().Name} messages.");
                }
            }
        }
        finally
        {
            await _closed.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>Ends every run it has as lost, and closes the connection. The first reason is the one kept.</summary>
    public void Lose(string reason)
    {
        Execution[] executions;
        lock (_gate)
        {
            if (_lost is not null)
            {
                return;
            }

            _lost = new WorkerLostException($"Agent '{AgentId}' was lost. {reason}");
            LeftCleanly = _draining && _leases.Count == 0;
            executions = [.. _leases.Values];
            _leases.Clear();
        }

        foreach (var execution in executions)
        {
            execution.Ended.TrySetException(_lost);
        }

        _ = _closed.CancelAsync();
        _ = _connection.DisposeAsync().AsTask();
    }

    private static void Observe(Task task) =>
        _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);

    private Execution? Find(Guid? lease)
    {
        lock (_gate)
        {
            return lease is { } id ? _leases.GetValueOrDefault(id) : null;
        }
    }

    private void End(TaskEnded ended)
    {
        Execution? execution = null;
        lock (_gate)
        {
            if (ended.LeaseId is { } id && _leases.Remove(id, out var found))
            {
                execution = found;
            }
        }

        if (execution is null)
        {
            // A lease that was given up on: its result is ignored, so it can't overwrite a later attempt's.
            LogLateResult(AgentId, ended.RunId, ended.State);
            return;
        }

        if (ended.State == TaskRunState.Cancelled && !execution.CancelRequested)
        {
            // Nobody asked, so the agent is shutting down. Without this, the retry could come straight back.
            lock (_gate)
            {
                _draining = true;
            }
        }

        if (ended.State == TaskRunState.Succeeded && execution is { StartedAt: > 0, TaskType: { } taskType })
        {
            _server.RecordDuration(AgentId, taskType, _server.Time.GetElapsedTime(execution.StartedAt), Capabilities?.SpeedScore);
        }

        execution.Ended.TrySetResult(ended);
        _server.Match();
    }

    private async Task HeartbeatAsync(CancellationToken cancellationToken)
    {
        var options = _server.Options;
        var seen = _connection.Activity;
        var seenAt = _server.Time.GetUtcNow();
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(options.HeartbeatInterval, _server.Time, cancellationToken).ConfigureAwait(false);
            var now = _server.Time.GetUtcNow();
            if (_connection.Activity != seen)
            {
                (seen, seenAt) = (_connection.Activity, now);
            }
            else if (now - seenAt >= options.LostAfter)
            {
                Lose($"It sent nothing for {now - seenAt:g}.");
                return;
            }

            Observe(_connection.SendAsync(new Ping(), CancellationToken.None));
        }
    }

    [LoggerMessage(EventId = 50, Level = LogLevel.Information, Message = "Agent {AgentId} is draining: it takes no more work.")]
    private partial void LogDraining(string agentId);

    [LoggerMessage(EventId = 51, Level = LogLevel.Warning, Message = "Agent {AgentId} reported run {RunId} as {State} under a lease that was given up on. It's ignored.")]
    private partial void LogLateResult(string agentId, Guid runId, TaskRunState state);

    [LoggerMessage(EventId = 52, Level = LogLevel.Error, Message = "Agent {AgentId} didn't confirm within {GracePeriod} that run {RunId} ({TaskType}) stopped. Its slot stays taken until it does.")]
    private partial void LogCancelIgnored(string agentId, Guid runId, string taskType, TimeSpan gracePeriod);


    /// <summary>One run under lease.</summary>
    private sealed class Execution
    {
        private int _started;

        public TaskCompletionSource<TaskEnded> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Action? OnStarted { get; set; }

        public bool CancelRequested { get; set; }

        public string? TaskType { get; set; }

        /// <summary>When the agent said the task started, as a timestamp, or 0 if it hasn't.</summary>
        public long StartedAt { get; private set; }

        /// <summary>Whether the agent can kill the task if it ignores being cancelled.</summary>
        public bool CanKill { get; private set; }

        public void Start(long now, bool canKill)
        {
            if (Interlocked.Exchange(ref _started, 1) == 0)
            {
                StartedAt = now;
                CanKill = canKill;
                OnStarted?.Invoke();
            }
        }
    }
}
