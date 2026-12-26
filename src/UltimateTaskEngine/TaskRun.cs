using System.Diagnostics.CodeAnalysis;

namespace UltimateTaskEngine;

/// <summary>The record of one execution of a task or pipeline. Safe to read from any thread.</summary>
public sealed class TaskRun
{
    private readonly Lock _gate = new();
    private readonly List<TaskRunTransition> _history = [];
    private TaskRunState _state = TaskRunState.Created;
    private Exception? _error;
    private int _attempts;

    internal TaskRun(Guid id, string taskType, DateTimeOffset createdAt, Guid? parentId = null, string? stepId = null, DateTimeOffset? runStartedAt = null)
    {
        Id = id;
        TaskType = taskType;
        CreatedAt = createdAt;
        ParentId = parentId;
        StepId = stepId;
        RunStartedAt = runStartedAt ?? createdAt;
    }

    /// <summary>The run's id.</summary>
    public Guid Id { get; }

    /// <summary>The registered name of the task type, or the pipeline's name for a pipeline's own run.</summary>
    public string TaskType { get; }

    /// <summary>The pipeline run this run is a step of, if any.</summary>
    public Guid? ParentId { get; }

    /// <summary>The id of the pipeline step this run executes, if any.</summary>
    public string? StepId { get; }

    /// <summary>When the run was created.</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>When the outermost run was created: the pipeline's, for its steps and their items. See <see cref="TaskContext.RunStartedAt"/>.</summary>
    internal DateTimeOffset RunStartedAt { get; }

    /// <summary>The current state.</summary>
    public TaskRunState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    /// <summary>How many times a worker has taken the run. More than 1 means it was retried.</summary>
    public int Attempts
    {
        get
        {
            lock (_gate)
            {
                return _attempts;
            }
        }
    }

    /// <summary>The exception that ended the run or, while it isn't over, its latest failed attempt.</summary>
    public Exception? Error
    {
        get
        {
            lock (_gate)
            {
                return _error;
            }
        }
    }

    /// <summary>Every state change so far, oldest first.</summary>
    public IReadOnlyList<TaskRunTransition> History
    {
        get
        {
            lock (_gate)
            {
                return [.. _history];
            }
        }
    }

    /// <summary>Moves the run, unless something else moved it first.</summary>
    /// <returns><see langword="false"/> if the run is no longer in <paramref name="from"/>.</returns>
    /// <exception cref="InvalidOperationException">The lifecycle never allows this move.</exception>
    internal bool TryTransition(
        TaskRunState from,
        TaskRunState to,
        DateTimeOffset at,
        string? reason,
        Exception? error,
        [NotNullWhen(true)] out TaskRunTransition? transition)
    {
        if (!TaskRunLifecycle.CanTransition(from, to))
        {
            throw new InvalidOperationException($"A task run can't move from {from} to {to}.");
        }

        lock (_gate)
        {
            if (_state != from)
            {
                transition = null;
                return false;
            }

            transition = new TaskRunTransition(from, to, at, reason);
            _state = to;
            if (error is not null || TaskRunLifecycle.IsFinal(to))
            {
                _error = error;
            }

            if (to == TaskRunState.Assigned)
            {
                _attempts++;
            }
            _history.Add(transition);
            return true;
        }
    }
}
