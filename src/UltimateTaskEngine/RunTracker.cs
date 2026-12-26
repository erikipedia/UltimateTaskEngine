using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine;

/// <summary>Knows the active runs, and is the only place that changes a run's state.</summary>
internal sealed partial class RunTracker(
    IEnumerable<ITaskRunObserver> observers, TimeProvider time, ILogger<RunTracker> logger)
{
    private readonly ITaskRunObserver[] _observers = [.. observers];
    private readonly ConcurrentDictionary<Guid, RunEntry> _active = new();
    private readonly TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _draining;

    /// <summary>The active runs that hold or wait for a worker. Pipelines' own runs don't count.</summary>
    public int ActiveTaskCount => _active.Values.Count(e => e is TaskRunEntry);

    public bool HasActive(WorkerKind worker) =>
        _active.Values.Any(e => e is TaskRunEntry task && task.Descriptor.Policy.Worker == worker);

    public TaskRun CreateRun(string name, TaskRun? parent = null, string? stepId = null, Guid? id = null)
    {
        var now = time.GetUtcNow();
        return new TaskRun(id ?? Guid.CreateVersion7(now), name, now, parent?.Id, stepId, parent?.RunStartedAt);
    }

    public void Add(RunEntry entry) => _active[entry.Run.Id] = entry;

    /// <summary>Returns a task that completes when no run is active. Call once no new runs can be added.</summary>
    public Task DrainAsync()
    {
        _draining = true;
        SignalIfIdle();
        return _idle.Task;
    }

    /// <summary>Moves a run, logs it and tells the observers. Returns false if the run had already moved on.</summary>
    public bool TryMove(
        RunEntry entry,
        TaskRunState from,
        TaskRunState to,
        string? reason = null,
        Exception? error = null,
        object? output = null,
        string? noOutputReason = null)
    {
        var run = entry.Run;
        if (!run.TryTransition(from, to, time.GetUtcNow(), reason, error, out var transition))
        {
            return false;
        }

        if (run.ParentId is { } parentId)
        {
            LogStepTransition(LevelFor(to), run.Id, run.StepId, parentId, run.TaskType, from, to, reason, error);
        }
        else
        {
            LogTransition(LevelFor(to), run.Id, run.TaskType, from, to, reason, error);
        }

        foreach (var observer in _observers)
        {
            try
            {
                observer.OnTransition(run, transition);
            }
            catch (Exception exception)
            {
                LogObserverFailed(observer.GetType(), run.Id, exception);
            }
        }

        if (TaskRunLifecycle.IsFinal(to))
        {
            var result = new TaskRunResult(to, output, error) { NoOutputReason = noOutputReason };
            entry.Complete(result);
            (entry as TaskRunEntry)?.OnEnded(result);
            _active.TryRemove(run.Id, out _);
            SignalIfIdle();
        }

        return true;
    }

    public void Cancel(RunEntry entry, string reason)
    {
        entry.RequestCancellation(reason);
        if (entry is PipelineRunEntry pipeline)
        {
            pipeline.CancelSteps(reason);
        }
        else
        {
            // Tried again if the run moves meanwhile. Once a worker has it, the worker sees the token and ends it.
            while (entry.Run.State is var state
                && state is TaskRunState.Created or TaskRunState.Queued or TaskRunState.WaitingForResources or TaskRunState.WaitingForRetry
                && !TryMove(entry, state, TaskRunState.Cancelled, reason))
            {
            }
        }
    }

    public void CancelAll(string reason)
    {
        // Pipelines cancel their own steps.
        foreach (var entry in _active.Values.Where(e => e.Run.ParentId is null))
        {
            Cancel(entry, reason);
        }
    }

    private static LogLevel LevelFor(TaskRunState state) => state switch
    {
        TaskRunState.Fatal => LogLevel.Critical,
        TaskRunState.Failed or TaskRunState.TimedOut or TaskRunState.OutOfMemory or TaskRunState.WorkerLost => LogLevel.Error,
        TaskRunState.Cancelled or TaskRunState.CannotExecute or TaskRunState.WaitingForRetry => LogLevel.Warning,
        TaskRunState.Succeeded or TaskRunState.Skipped => LogLevel.Information,
        _ => LogLevel.Debug,
    };

    private void SignalIfIdle()
    {
        if (_draining && _active.IsEmpty)
        {
            _idle.TrySetResult();
        }
    }

    [LoggerMessage(EventId = 1, Message = "Run {RunId} ({TaskType}): {From} -> {To}. {Reason}")]
    private partial void LogTransition(
        LogLevel level, Guid runId, string taskType, TaskRunState from, TaskRunState to, string? reason, Exception? exception);

    [LoggerMessage(EventId = 2, Level = LogLevel.Error, Message = "Observer {Observer} threw while handling run {RunId}.")]
    private partial void LogObserverFailed(Type observer, Guid runId, Exception exception);

    [LoggerMessage(EventId = 3, Message = "Run {RunId} (step {StepId} of {ParentRunId}, {TaskType}): {From} -> {To}. {Reason}")]
    private partial void LogStepTransition(
        LogLevel level,
        Guid runId,
        string? stepId,
        Guid parentRunId,
        string taskType,
        TaskRunState from,
        TaskRunState to,
        string? reason,
        Exception? exception);
}
