using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine;

/// <summary>What the engine knows about a connected agent.</summary>
/// <param name="AgentId">The agent's id.</param>
/// <param name="Machine">The name of the computer it runs on, as it says.</param>
/// <param name="Address">The address it connected from.</param>
/// <param name="Slots">How many tasks it runs at once.</param>
/// <param name="Running">How many it's running now.</param>
/// <param name="Draining">Whether it has asked for no more work.</param>
/// <param name="Tags">What it offers.</param>
/// <param name="TaskTypes">The task types it can run for this engine: those it has with the same input and output types.</param>
/// <param name="ConnectedAt">When it connected.</param>
/// <param name="Capabilities">What its computer has, as it said when it connected.</param>
/// <param name="Load">How busy its computer was at the last heartbeat.</param>
/// <param name="TypicalDurations">
/// How long its runs that succeeded took, by task type: a running average that leans toward recent runs.
/// </param>
public sealed record AgentInfo(
    string AgentId,
    string Machine,
    string Address,
    int Slots,
    int Running,
    bool Draining,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> TaskTypes,
    DateTimeOffset ConnectedAt,
    AgentCapabilities? Capabilities,
    AgentLoad? Load,
    IReadOnlyDictionary<string, TimeSpan> TypicalDurations);

/// <summary>
/// Accepts agents and gives them the runs whose policy is <see cref="WorkerKind.Agent"/>. A run waits until an
/// agent that has its task type and tags has a free slot; the agent with the most free slots gets it.
/// </summary>
internal sealed partial class AgentServer : IWorker, IAsyncDisposable
{
    private const int MaxHelloBytes = 64 * 1024;
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RejectDelay = TimeSpan.FromSeconds(1);

    // How much each new run time counts against the average so far.
    private const double Learning = 0.3;

    // Agents expected to finish within 20%, or within half a second, of the best count as equally good and take turns.
    private const double SimilarRatio = 1.2;
    private const double SimilarSeconds = 0.5;

    // An agent with less free memory than this gets work only if no other agent can take it.
    private const long ShortOfMemoryBytes = 256L * 1024 * 1024;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, AgentSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<Waiter> _waiters = [];

    // Goes when the run does.
    private readonly ConditionalWeakTable<TaskRunEntry, HashSet<string>> _tried = new();
    private long _assignments;

    // Learned run times, by agent (upper case) and task type. They outlast a reconnect.
    private readonly Dictionary<(string AgentId, string TaskType), Timing> _timings = [];
    private readonly ConcurrentDictionary<Task, bool> _connections = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly AgentServerOptions _options;
    private readonly TaskRegistry _registry;
    private readonly RunTracker _tracker;
    private readonly JsonSerializerOptions _json;
    private readonly TimeSpan _gracePeriod;
    private readonly TimeProvider _time;
    private readonly ILogger<AgentServer> _logger;
    private TcpListener? _listener;
    private Task? _accepting;

    public AgentServer(
        AgentServerOptions options,
        TaskRegistry registry,
        RunTracker tracker,
        JsonSerializerOptions json,
        TimeSpan gracePeriod,
        TimeProvider time,
        ILoggerFactory loggers)
    {
        options.Validate();
        _options = options;
        _registry = registry;
        _tracker = tracker;
        _json = json;
        _gracePeriod = gracePeriod;
        _time = time;
        _logger = loggers.CreateLogger<AgentServer>();
    }

    /// <summary>An agent's task can't be killed from here, but an attempt always ends within the grace period.</summary>
    public bool CanKill => true;

    /// <summary>The port it listens on; useful when it was 0, which picks a free one.</summary>
    public int Port => (_listener?.LocalEndpoint as IPEndPoint)?.Port ?? _options.Port;

    public IReadOnlyList<AgentInfo> Agents
    {
        get
        {
            lock (_gate)
            {
                return [.. _sessions.Values.Select(s => s.Info(TypicalDurations(s.AgentId)))];
            }
        }
    }

    internal JsonSerializerOptions Json => _json;

    internal TimeSpan GracePeriod => _gracePeriod;

    internal TimeProvider Time => _time;

    internal ILogger Logger => _logger;

    internal AgentServerOptions Options => _options;

    public void Start()
    {
        _listener = new TcpListener(_options.Address, _options.Port);
        _listener.Start();
        _accepting = AcceptAsync();
        LogListening(_options.Address, Port, _options.Agents.Count);
    }

    /// <summary>Stops accepting agents and disconnects the ones that are connected. They keep trying to reconnect.</summary>
    public async Task StopAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        _listener?.Stop();
        AgentSession[] sessions;
        lock (_gate)
        {
            sessions = [.. _sessions.Values];
        }

        foreach (var session in sessions)
        {
            session.Lose("The engine stopped.");
        }

        if (_accepting is not null)
        {
            await _accepting.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await Task.WhenAll(_connections.Keys).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _stopping.Dispose();
    }

    public async Task<AttemptOutcome> AttemptAsync(TaskRunEntry entry, CancellationToken timeout, CancellationToken either)
    {
        try
        {
            either.ThrowIfCancellationRequested();
            var input = JsonSerializer.SerializeToElement(entry.GetInput(), entry.Descriptor.InputType, _json);
            var (session, lease) = await AssignAsync(entry, either).ConfigureAwait(false);
            var ended = await session.ExecuteAsync(
                lease,
                new RunTask(RunInfo.Of(entry.Run), input, lease),
                () => _tracker.TryMove(entry, TaskRunState.Assigned, TaskRunState.Running),
                either).ConfigureAwait(false);
            if (ended is null)
            {
                // The agent didn't confirm in time that the task stopped. Another attempt could run a second copy.
                return AttemptOutcome.FromError(entry, new OperationCanceledException(either), timeout) with { WorthRetrying = false };
            }

            return ended switch
            {
                { State: TaskRunState.Succeeded, Output: var output } => new AttemptOutcome(
                    TaskRunState.Succeeded, Output: output?.Deserialize(entry.Descriptor.OutputType, _json)),
                { State: TaskRunState.CannotExecute } => AttemptOutcome.CannotExecute,
                { State: TaskRunState.Cancelled } when either.IsCancellationRequested => throw new OperationCanceledException(either),

                // Nobody here asked, so the agent is shutting down. Another agent may run it.
                { State: TaskRunState.Cancelled } => throw new WorkerLostException($"Agent '{session.AgentId}' stopped the task because it's shutting down."),

                // The task's own process on the agent. The agent itself is fine.
                { State: TaskRunState.WorkerLost, Error: { } error } => throw new WorkerLostException(
                    $"On agent '{session.AgentId}': {error.Message}", null, new RemoteTaskException(error)) { IsSafeToRetry = error.WorthRetrying },
                { Error: { } error } => timeout.IsCancellationRequested
                    ? AttemptOutcome.FromError(entry, new RemoteTaskException(error), timeout)
                    : new AttemptOutcome(ended.State, Error: new RemoteTaskException(error)) { WorthRetrying = error.WorthRetrying },
                _ => throw new InvalidDataException($"The agent ended the task as {ended.State}, without an error."),
            };
        }
        catch (Exception exception)
        {
            return AttemptOutcome.FromError(entry, exception, timeout);
        }
    }

    /// <summary>Gives waiting runs to agents with free slots, in the order the runs started waiting.</summary>
    internal void Match()
    {
        var matched = new List<(Waiter Waiter, AgentSession Session, Guid Lease)>();
        lock (_gate)
        {
            for (var node = _waiters.First; node is not null;)
            {
                var next = node.Next;
                var waiter = node.Value;
                if (Choose(waiter) is var (best, reason) && best is not null)
                {
                    waiter.Reason = reason;
                    var lease = Guid.NewGuid();
                    best.Reserve(lease);
                    best.LastAssigned = ++_assignments;
                    waiter.Tried.Add(best.AgentId);
                    _waiters.Remove(node);
                    matched.Add((waiter, best, lease));
                }

                node = next;
            }
        }

        // Outside the lock: whoever waits continues on its own thread.
        foreach (var (waiter, session, lease) in matched)
        {
            if (!waiter.Assigned.TrySetResult((session, lease)))
            {
                session.Release(lease);
            }
        }
    }

    /// <summary>Remembers how long a run took on an agent, for choosing agents later.</summary>
    internal void RecordDuration(string agentId, string taskType, TimeSpan elapsed, double? speed)
    {
        lock (_gate)
        {
            var key = (agentId.ToUpperInvariant(), taskType);
            var seconds = elapsed.TotalSeconds;
            _timings[key] = _timings.TryGetValue(key, out var old)
                ? new Timing(old.Seconds + (Learning * (seconds - old.Seconds)), old.Count + 1, speed)
                : new Timing(seconds, 1, speed);
        }
    }

    /// <summary>
    /// Picks the agent for a run, among those with a free slot that can run it. In order: an agent that hasn't
    /// tried the run; one that isn't short of memory; one expected to finish soonest, counting agents within
    /// 20% of the best as equal; among those, the most free slots, then the one used least recently.
    /// </summary>
    /// <returns>The agent and why, or null if none can take it now. Called under the lock.</returns>
    private (AgentSession? Session, string? Reason) Choose(Waiter waiter)
    {
        var candidates = _sessions.Values.Where(s => s.Free > 0 && s.CanRun(waiter.Signature, waiter.Tags)).ToList();
        if (candidates.Count == 0)
        {
            return (null, null);
        }

        candidates = Prefer(candidates, s => !waiter.Tried.Contains(s.AgentId));
        candidates = Prefer(candidates, s => !IsShortOfMemory(s));
        var (estimates, inSeconds) = Estimate(candidates, waiter.Signature.Name);
        var best = estimates.Min(e => e.Estimate);
        var limit = inSeconds ? Math.Max(best * SimilarRatio, best + SimilarSeconds) : best * SimilarRatio;
        var (session, estimate) = estimates
            .Where(e => e.Estimate <= limit)
            .OrderByDescending(e => e.Session.Free)
            .ThenBy(e => e.Session.LastAssigned)
            .First();
        return (session, inSeconds
            ? $"expected to take {estimate:0.##} s, the best of {estimates.Count}"
            : $"no timings for {waiter.Signature.Name} yet; speed {session.Capabilities?.SpeedScore.ToString(CultureInfo.InvariantCulture) ?? "unknown"}");

        static List<AgentSession> Prefer(List<AgentSession> sessions, Func<AgentSession, bool> preferred) =>
            sessions.Where(preferred).ToList() is { Count: > 0 } some ? some : sessions;
    }

    /// <summary>
    /// How long each agent would take, made longer by how busy its processors are. From its own past runs of the
    /// task type; otherwise from other agents' runs, scaled by speed scores. With no past runs of the type at all,
    /// a relative figure from speed scores alone.
    /// </summary>
    private (List<(AgentSession Session, double Estimate)> Estimates, bool InSeconds) Estimate(
        List<AgentSession> candidates, string taskType)
    {
        var known = _timings.Where(t => t.Key.TaskType == taskType).Select(t => t.Value).ToList();
        var speeds = candidates.Select(s => s.Capabilities?.SpeedScore ?? 0).Where(v => v > 0).Order().ToList();
        var typicalSpeed = speeds.Count > 0 ? speeds[speeds.Count / 2] : 1;
        var estimates = candidates.Select(s =>
        {
            var speed = s.Capabilities?.SpeedScore is > 0 and var own ? own : typicalSpeed;
            var seconds = known.Count == 0
                ? 1 / speed
                : _timings.TryGetValue((s.AgentId.ToUpperInvariant(), taskType), out var mine)
                    ? mine.Seconds
                    : known.Average(k => k.Seconds * (k.Speed ?? speed) / speed);
            return (s, seconds * (1 + BusyNow(s)));
        }).ToList();
        return (estimates, known.Count > 0);
    }

    /// <summary>How busy its processors are, from 0 to 1. Unknown or out of date counts as idle.</summary>
    private double BusyNow(AgentSession session) =>
        FreshLoad(session)?.CpuBusy ?? 0;

    private bool IsShortOfMemory(AgentSession session) =>
        FreshLoad(session)?.FreeMemoryBytes is { } free && free < ShortOfMemoryBytes;

    private AgentLoad? FreshLoad(AgentSession session) =>
        session.Load is { } load && _time.GetUtcNow() - load.ReportedAt <= _options.LostAfter ? load : null;

    private Dictionary<string, TimeSpan> TypicalDurations(string agentId)
    {
        var id = agentId.ToUpperInvariant();
        return _timings
            .Where(t => t.Key.AgentId == id)
            .ToDictionary(t => t.Key.TaskType, t => TimeSpan.FromSeconds(t.Value.Seconds), StringComparer.Ordinal);
    }

    private async Task<(AgentSession Session, Guid Lease)> AssignAsync(TaskRunEntry entry, CancellationToken cancellationToken)
    {
        var waiter = new Waiter(TaskSignature.Of(entry.Descriptor), [.. entry.Descriptor.Policy.AgentTags], _tried.GetValue(entry, _ => new(StringComparer.OrdinalIgnoreCase)));
        LinkedListNode<Waiter> node;
        bool anyCanRun;
        lock (_gate)
        {
            node = _waiters.AddLast(waiter);
            anyCanRun = _sessions.Values.Any(s => s.CanRun(waiter.Signature, waiter.Tags));
        }

        if (!anyCanRun)
        {
            LogNoAgent(entry.Run.Id, entry.Run.TaskType, waiter.Tags.Length == 0 ? "none" : string.Join(", ", waiter.Tags));
        }

        Match();
        using var registration = cancellationToken.Register(() =>
        {
            lock (_gate)
            {
                if (node.List is null)
                {
                    return;
                }

                _waiters.Remove(node);
            }

            waiter.Assigned.TrySetCanceled(cancellationToken);
        });
        var assigned = await waiter.Assigned.Task.ConfigureAwait(false);
        LogAssigned(entry.Run.Id, entry.Run.TaskType, assigned.Session.AgentId, assigned.Lease, waiter.Reason ?? "");
        return assigned;
    }

    private async Task AcceptAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(_stopping.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                if (_stopping.IsCancellationRequested)
                {
                    return;
                }

                LogAcceptFailed(exception);
                continue;
            }

            var connection = Task.Run(() => HandleAsync(client));
            _connections[connection] = true;
            _ = connection.ContinueWith(t => _connections.TryRemove(t, out _), TaskScheduler.Default);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        var address = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
        using (client)
        {
            client.NoDelay = true;
            var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            var connection = new MessageConnection(ssl) { MaxReadBytes = MaxHelloBytes };
            await using (connection.ConfigureAwait(false))
            {
                AgentSession? session = null;
                try
                {
                    session = await AcceptAgentAsync(ssl, connection, address).ConfigureAwait(false);
                    if (session is null)
                    {
                        return;
                    }

                    await session.RunAsync(_stopping.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or AuthenticationException or InvalidDataException
                    or OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    if (session is null && !_stopping.IsCancellationRequested)
                    {
                        LogHandshakeFailed(address, exception.Message);
                    }
                }
                finally
                {
                    if (session is not null)
                    {
                        lock (_gate)
                        {
                            if (_sessions.TryGetValue(session.AgentId, out var current) && current == session)
                            {
                                _sessions.Remove(session.AgentId);
                            }
                        }

                        session.Lose(_stopping.IsCancellationRequested ? "The engine stopped." : "Its connection closed.");
                        if (session.LeftCleanly)
                        {
                            LogLeft(session.AgentId, address);
                        }
                        else
                        {
                            LogDisconnected(session.AgentId, address, session.LostReason);
                        }
                    }
                }
            }
        }
    }

    /// <summary>The TLS handshake and the agent's hello. Returns null if the agent wasn't accepted.</summary>
    private async Task<AgentSession?> AcceptAgentAsync(SslStream ssl, MessageConnection connection, string address)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        limit.CancelAfter(HelloTimeout);
        await ssl.AuthenticateAsServerAsync(
            new SslServerAuthenticationOptions
            {
                ServerCertificate = _options.Certificate,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ClientCertificateRequired = false,
            },
            limit.Token).ConfigureAwait(false);

        var message = await connection.ReadAsync(limit.Token).ConfigureAwait(false);
        if (message is not AgentHello hello)
        {
            LogHandshakeFailed(address, message is null ? "It closed the connection." : $"It sent {message.GetType().Name} first.");
            return null;
        }

        var problem = Check(hello);
        if (problem is not null)
        {
            LogRejected(hello.AgentId, address, problem);

            // Slows down guessing keys. The reason given doesn't say whether the id or the key was wrong.
            await Task.Delay(RejectDelay, _time, limit.Token).ConfigureAwait(false);
            var reason = problem.StartsWith("Key:", StringComparison.Ordinal) ? "The agent id or key isn't accepted." : problem;
            await connection.SendAsync(new AgentRejected(reason)).ConfigureAwait(false);
            return null;
        }

        connection.MaxReadBytes = MessageConnection.MaxMessageBytes;
        var session = new AgentSession(this, hello, connection, address, _registry);

        // Before anyone can give it work: the agent expects the welcome first, and if it can't be sent there's no session.
        await connection.SendAsync(new AgentWelcome(Environment.MachineName, _options.HeartbeatInterval, _gracePeriod), limit.Token).ConfigureAwait(false);
        AgentSession? replaced;
        lock (_gate)
        {
            _sessions.TryGetValue(hello.AgentId, out replaced);
            _sessions[hello.AgentId] = session;
        }

        replaced?.Lose("The same agent connected again.");
        LogConnected(hello.AgentId, hello.Machine, address, hello.Slots, session.TaskTypeCount, hello.TaskTypes.Count);
        Match();
        return session;
    }

    private string? Check(AgentHello hello)
    {
        if (hello.ProtocolVersion != AgentHello.CurrentVersion)
        {
            return $"The agent speaks protocol {hello.ProtocolVersion}, and the server {AgentHello.CurrentVersion}.";
        }

        if (string.IsNullOrWhiteSpace(hello.AgentId) || !_options.Agents.TryGetValue(hello.AgentId, out var hash)
            || string.IsNullOrEmpty(hello.Key) || !AgentKeys.Matches(hello.Key, hash))
        {
            return "Key: the agent id is unknown or the key is wrong.";
        }

        return hello.Slots is < 1 or > 1024 ? $"An agent can't have {hello.Slots} slots." : null;
    }

    /// <summary>A learned run time: the running average, how many runs it's from, and the agent's speed score.</summary>
    private sealed record Timing(double Seconds, int Count, double? Speed);

    /// <summary>A run waiting for an agent.</summary>
    /// <param name="Signature">Its task type, with input and output types.</param>
    /// <param name="Tags">The tags an agent must have.</param>
    /// <param name="Tried">The agents that earlier attempts of the run went to. Only changed under the lock.</param>
    private sealed record Waiter(TaskSignature Signature, string[] Tags, HashSet<string> Tried)
    {
        /// <summary>Why it went to the agent it went to, for the log.</summary>
        public string? Reason { get; set; }

        public TaskCompletionSource<(AgentSession Session, Guid Lease)> Assigned { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [LoggerMessage(EventId = 40, Level = LogLevel.Information, Message = "Agent server listening on {Address}:{Port} for {Count} agent(s).")]
    private partial void LogListening(IPAddress address, int port, int count);

    [LoggerMessage(EventId = 41, Level = LogLevel.Information, Message = "Agent {AgentId} on {Machine} connected from {Address}, with {Slots} slot(s) and {Usable} of its {Offered} task type(s) usable here.")]
    private partial void LogConnected(string agentId, string machine, string address, int slots, int usable, int offered);

    [LoggerMessage(EventId = 42, Level = LogLevel.Warning, Message = "Agent {AgentId} disconnected from {Address}: {Reason}")]
    private partial void LogDisconnected(string agentId, string address, string? reason);

    [LoggerMessage(EventId = 48, Level = LogLevel.Information, Message = "Agent {AgentId} at {Address} drained and left.")]
    private partial void LogLeft(string agentId, string address);

    [LoggerMessage(EventId = 43, Level = LogLevel.Warning, Message = "Agent {AgentId} from {Address} wasn't accepted: {Reason}")]
    private partial void LogRejected(string agentId, string address, string reason);

    [LoggerMessage(EventId = 44, Level = LogLevel.Warning, Message = "A connection from {Address} ended before it became an agent: {Reason}")]
    private partial void LogHandshakeFailed(string address, string reason);

    [LoggerMessage(EventId = 45, Level = LogLevel.Warning, Message = "Run {RunId} ({TaskType}) waits for an agent, but no connected agent can run it (tags needed: {Tags}).")]
    private partial void LogNoAgent(Guid runId, string taskType, string tags);

    [LoggerMessage(EventId = 46, Level = LogLevel.Debug, Message = "Run {RunId} ({TaskType}) goes to agent {AgentId} under lease {LeaseId}: {Reason}.")]
    private partial void LogAssigned(Guid runId, string taskType, string agentId, Guid leaseId, string reason);

    [LoggerMessage(EventId = 47, Level = LogLevel.Error, Message = "The agent server couldn't accept a connection.")]
    private partial void LogAcceptFailed(Exception exception);
}
