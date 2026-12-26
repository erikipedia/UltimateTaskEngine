using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine;

/// <summary>What a task can see about its own run.</summary>
public sealed class TaskContext
{
    internal TaskContext(RunInfo run, ILogger logger)
    {
        RunId = run.RunId;
        TaskType = run.TaskType;
        ParentRunId = run.ParentRunId;
        StepId = run.StepId;
        Attempt = run.Attempt;
        RunStartedAt = run.RunStartedAt;
        Logger = logger;
    }

    /// <summary>The id of this run.</summary>
    public Guid RunId { get; }

    /// <summary>The registered name of the task type.</summary>
    public string TaskType { get; }

    /// <summary>The id of the pipeline run this run belongs to, if any.</summary>
    public Guid? ParentRunId { get; }

    /// <summary>The id of the pipeline step this run executes, if any.</summary>
    public string? StepId { get; }

    /// <summary>Which attempt this is, starting at 1.</summary>
    public int Attempt { get; }

    /// <summary>
    /// When the run started, in UTC: the whole pipeline's run for a step, so it's the same for every step, item and
    /// attempt, on every computer. Use it instead of the clock, so that results agree with each other.
    /// </summary>
    public DateTimeOffset RunStartedAt { get; }

    /// <summary>A logger whose entries carry the run id and task type, and the pipeline run and step if any.</summary>
    public ILogger Logger { get; }
}
