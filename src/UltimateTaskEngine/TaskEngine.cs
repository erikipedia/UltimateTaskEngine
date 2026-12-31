using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine;

/// <summary>Queues runs of tasks and pipelines, and executes them.</summary>
/// <remarks>An engine is started once and stopped once. Runs can be submitted before it starts.</remarks>
public sealed partial class TaskEngine : IAsyncDisposable, IDisposable
{
    private readonly Channel<TaskRunEntry> _queue = Channel.CreateUnbounded<TaskRunEntry>();
    private readonly Lock _lifecycle = new();
    private readonly TaskEngineOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<TaskEngine> _logger;
    private readonly RunTracker _tracker;
    private readonly ChildProcessPool _childProcesses;
    private readonly AgentServer? _agentServer;
    private readonly Dispatcher _dispatcher;
    private Task? _work;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskEngineFatalException? _fatal;
    private bool _stopping;

    internal TaskEngine(
        TaskRegistry registry,
        IServiceScopeFactory scopes,
        IEnumerable<ITaskRunObserver> observers,
        TaskEngineOptions options,
        TimeProvider time,
        ILoggerFactory loggers)
    {
        options.Validate();
        Registry = registry;
        _options = options;
        _time = time;
        _logger = loggers.CreateLogger<TaskEngine>();
        _tracker = new RunTracker(observers, time, loggers.CreateLogger<RunTracker>());
        _childProcesses = new ChildProcessPool(registry, options.WorkerProcesses, options.CancellationGracePeriod, time, loggers);
        var workers = new Dictionary<WorkerKind, IWorker>
        {
            [WorkerKind.InProcess] = new InProcessWorker(_tracker, scopes, loggers),
            [WorkerKind.ChildProcess] = new ChildProcessWorker(
                _tracker, _childProcesses, options.WorkerProcesses.Json, options.CancellationGracePeriod),
        };
        if (options.AgentServer is { } agentServer)
        {
            _agentServer = new AgentServer(agentServer, registry, _tracker, options.WorkerProcesses.Json, options.CancellationGracePeriod, time, loggers);
            workers[WorkerKind.Agent] = _agentServer;
        }
        else if (registry.Descriptors.FirstOrDefault(d => d.Policy.Worker == WorkerKind.Agent) is { } remote)
        {
            // Otherwise its runs would wait for an agent that can never connect.
            throw new InvalidOperationException(
                $"Task type '{remote.Name}' runs on agents, but the engine has no agent server. Set {nameof(TaskEngineOptions)}.{nameof(TaskEngineOptions.AgentServer)}.");
        }

        _dispatcher = new Dispatcher(
            _queue.Reader,
            Enqueue,
            OnFatal,
            _tracker,
            workers,
            options.CancellationGracePeriod,
            time,
            loggers.CreateLogger<Dispatcher>());
    }

    /// <summary>The task types this engine can run.</summary>
    public TaskRegistry Registry { get; }

    /// <summary>The agents connected now. Empty without <see cref="TaskEngineOptions.AgentServer"/>.</summary>
    public IReadOnlyList<AgentInfo> Agents => _agentServer?.Agents ?? [];

    /// <summary>Whether it takes no more runs, because it's being stopped or a task's failure stopped it.</summary>
    internal bool IsStopping
    {
        get
        {
            lock (_lifecycle)
            {
                return _stopping;
            }
        }
    }

    /// <summary>The port the agent server listens on, once started, or null without one.</summary>
    public int? AgentServerPort => _agentServer?.Port;

    /// <summary>
    /// Completes when the engine has stopped. Faults with a <see cref="TaskEngineFatalException"/> if it
    /// stopped because of a task whose policy is <see cref="FailureAction.StopEngine"/>. Await it in the host
    /// application to let such a failure end the process.
    /// </summary>
    public Task Completion => _completion.Task;

    /// <summary>Starts executing queued runs.</summary>
    /// <exception cref="InvalidOperationException">
    /// The engine was already started or stopped, or this process is itself a worker of another engine.
    /// </exception>
    public void Start()
    {
        if (WorkerProcess.IsCurrent)
        {
            // Otherwise its engine would start workers that start engines that start workers.
            throw new InvalidOperationException(
                "This process was started to execute tasks for another engine, so it can't start one of its own. "
                + $"The application must check {nameof(WorkerProcess)}.{nameof(WorkerProcess.IsCurrent)} "
                + $"and call {nameof(WorkerProcess)}.{nameof(WorkerProcess.RunAsync)} before it starts anything else.");
        }

        lock (_lifecycle)
        {
            if (_stopping || _work is not null)
            {
                throw new InvalidOperationException("The engine can only be started once.");
            }

            // First, so a port that's in use stops the start before any work begins.
            _agentServer?.Start();
            _work = _dispatcher.RunAsync(_options.MaxConcurrentTasks, Registry.Descriptors);
        }

        LogStarted(_options.MaxConcurrentTasks, Registry.Descriptors.Count);
    }

    /// <summary>Queues a run.</summary>
    /// <param name="taskType">The registered name of the task type.</param>
    /// <param name="input">The input. It must fit the task's declared input type.</param>
    /// <returns>A handle for following the run.</returns>
    /// <exception cref="KeyNotFoundException">No task type has that name.</exception>
    /// <exception cref="ArgumentException">The input doesn't fit the task.</exception>
    /// <exception cref="InvalidOperationException">The engine is stopping or has stopped.</exception>
    public TaskRunHandle Submit(string taskType, object? input)
    {
        ArgumentNullException.ThrowIfNull(taskType);
        var descriptor = Registry.Get(taskType);
        if (!descriptor.AcceptsInput(input))
        {
            throw new ArgumentException(
                $"Task type '{descriptor.Name}' takes {descriptor.InputType}, not {input?.GetType().ToString() ?? "null"}.",
                nameof(input));
        }

        var entry = new TaskRunEntry(_tracker.CreateRun(descriptor.Name), descriptor, () => input);
        Accept(entry);
        Enqueue(entry, TaskRunState.Created);
        return new TaskRunHandle(entry.Run, entry.Completion, () => _tracker.Cancel(entry, "Cancellation was requested."));
    }

    /// <summary>Checks a pipeline definition against this engine's task types.</summary>
    /// <param name="definition">The definition.</param>
    /// <returns>A pipeline that can be submitted any number of times.</returns>
    /// <exception cref="PipelineDefinitionException">Something in the definition is wrong.</exception>
    public Pipeline CreatePipeline(PipelineDefinition definition) => Pipeline.Create(definition, Registry);

    /// <summary>Starts a run of a pipeline. Steps that don't depend on each other can run at the same time.</summary>
    /// <remarks>If a step doesn't succeed, the steps that haven't ended are cancelled and the pipeline fails.</remarks>
    /// <param name="pipeline">The pipeline, created by this engine.</param>
    /// <param name="input">The pipeline's input. Leave out if no step uses it.</param>
    /// <returns>A handle for following the run.</returns>
    /// <exception cref="ArgumentException">The input doesn't fit, or the pipeline belongs to another engine.</exception>
    /// <exception cref="InvalidOperationException">The engine is stopping or has stopped.</exception>
    public PipelineRunHandle Submit(Pipeline pipeline, object? input = null) => Submit(pipeline, input, null);

    /// <summary>The same, for a run whose id was already given out.</summary>
    internal PipelineRunHandle Submit(Pipeline pipeline, object? input, Guid? id)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        if (pipeline.Registry != Registry)
        {
            throw new ArgumentException($"Pipeline '{pipeline.Name}' was created for a different engine.", nameof(pipeline));
        }

        pipeline.CheckInput(input);
        var entry = new PipelineRunEntry(pipeline, input, _tracker, step => Enqueue(step, TaskRunState.Created), _options.MaxForEachItems, id);
        Accept([entry, .. entry.Steps]);
        entry.Start();
        return new PipelineRunHandle(entry, () => _tracker.Cancel(entry, "Cancellation was requested."));
    }

    /// <summary>
    /// Stops taking new runs and finishes the submitted ones, including retries and every step of pipelines.
    /// If the token is cancelled first, cancels whatever is left. An engine that was never started cancels
    /// its runs.
    /// </summary>
    /// <param name="cancellationToken">Cancel this to stop waiting for queued work.</param>
    /// <returns>A task that completes when nothing is running.</returns>
    /// <exception cref="TimeoutException">
    /// Some tasks ignored cancellation for longer than <see cref="TaskEngineOptions.CancellationGracePeriod"/>
    /// and may still be running.
    /// </exception>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task? work;
        lock (_lifecycle)
        {
            _stopping = true;
            work = _work;
        }

        if (work is null)
        {
            _tracker.CancelAll("The engine stopped before it was started.");
            if (_agentServer is not null)
            {
                await _agentServer.StopAsync().ConfigureAwait(false);
            }

            Complete();
            return;
        }

        // The queue stays open until nothing is active, because pipelines and retries still add to it.
        var idle = _tracker.DrainAsync();
        try
        {
            try
            {
                await idle.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _tracker.CancelAll("The engine is stopping.");

                // Child processes, here or on an agent, are killed after the grace period, which takes a moment longer.
                var canKill = _tracker.HasActive(WorkerKind.ChildProcess) || _tracker.HasActive(WorkerKind.Agent);
                var limit = _options.CancellationGracePeriod + (canKill ? ChildProcess.KillAllowance : TimeSpan.Zero);
                await idle.WaitAsync(limit, _time, CancellationToken.None).ConfigureAwait(false);
            }

            // Tasks that outlived their time limit have no active run any more, but still hold a slot.
            _queue.Writer.TryComplete();
            await work.WaitAsync(_options.CancellationGracePeriod, _time, CancellationToken.None).ConfigureAwait(false);
            await _childProcesses.StopAsync().ConfigureAwait(false);
            LogStopped();
        }
        catch (TimeoutException)
        {
            _queue.Writer.TryComplete();
            var stuck = _tracker.ActiveTaskCount + _dispatcher.AbandonedCount;
            LogStuck(stuck, _options.CancellationGracePeriod);
            await _childProcesses.StopAsync().ConfigureAwait(false);
            throw new TimeoutException($"{stuck} task(s) ignored cancellation and may still be running.");
        }
        finally
        {
            // After the work, so agents can finish what they have. They keep trying to reconnect.
            if (_agentServer is not null)
            {
                await _agentServer.StopAsync().ConfigureAwait(false);
            }

            Complete();
        }
    }

    /// <summary>Cancels everything and waits for it to end, up to the grace period.</summary>
    /// <returns>A task that completes when the engine has stopped.</returns>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync(new CancellationToken(canceled: true)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Already logged. Disposal shouldn't throw.
        }
    }

    /// <summary>Cancels everything without waiting. Prefer <see cref="DisposeAsync"/>.</summary>
    public void Dispose() => _ = DisposeAsync().AsTask();

    private void OnFatal(TaskRun run, Exception error)
    {
        // The first fatal failure is the one that's reported.
        var fatal = new TaskEngineFatalException(run, error);
        if (Interlocked.CompareExchange(ref _fatal, fatal, null) is null)
        {
            LogFatal(run.Id, run.TaskType, fatal);

            // Not awaited: this is called by a worker slot, which stopping waits for.
            _ = DisposeAsync().AsTask();
        }
    }

    private void Complete()
    {
        if (_fatal is { } fatal)
        {
            _completion.TrySetException(fatal);
        }
        else
        {
            _completion.TrySetResult();
        }
    }

    /// <summary>Registers new runs, all or none. Once stopping begins, no more can get in.</summary>
    private void Accept(params ReadOnlySpan<RunEntry> entries)
    {
        lock (_lifecycle)
        {
            if (_stopping)
            {
                throw new InvalidOperationException("The engine is stopping and takes no new runs.");
            }

            foreach (var entry in entries)
            {
                _tracker.Add(entry);
            }
        }
    }

    private bool Enqueue(TaskRunEntry entry, TaskRunState from)
    {
        // The move fails if the run was cancelled first. The write fails if stopping gave up on stuck tasks.
        if (!_tracker.TryMove(entry, from, TaskRunState.Queued))
        {
            return false;
        }

        if (_queue.Writer.TryWrite(entry))
        {
            return true;
        }

        _tracker.Cancel(entry, "The engine is stopping.");
        return false;
    }

    [LoggerMessage(EventId = 10, Level = LogLevel.Information, Message = "Engine started with {Slots} slots and {TaskTypes} task types.")]
    private partial void LogStarted(int slots, int taskTypes);

    [LoggerMessage(EventId = 13, Level = LogLevel.Critical, Message = "Run {RunId} ({TaskType}) failed, and its policy is to stop the engine.")]
    private partial void LogFatal(Guid runId, string taskType, Exception exception);

    [LoggerMessage(EventId = 11, Level = LogLevel.Information, Message = "Engine stopped.")]
    private partial void LogStopped();

    [LoggerMessage(EventId = 12, Level = LogLevel.Critical, Message = "{Count} task(s) ignored cancellation for {GracePeriod} and may still be running.")]
    private partial void LogStuck(int count, TimeSpan gracePeriod);
}
