namespace UltimateTaskEngine;

/// <summary>What identifies one attempt of a run. Plain data, so it can be sent to another process.</summary>
internal sealed record RunInfo(Guid RunId, string TaskType, int Attempt, Guid? ParentRunId, string? StepId, DateTimeOffset RunStartedAt)
{
    public static RunInfo Of(TaskRun run) => new(run.Id, run.TaskType, run.Attempts, run.ParentId, run.StepId, run.RunStartedAt);

    /// <summary>The properties that every log entry about the attempt carries.</summary>
    public Dictionary<string, object> LogProperties()
    {
        var properties = new Dictionary<string, object>
        {
            ["RunId"] = RunId,
            ["TaskType"] = TaskType,
            ["Attempt"] = Attempt,
        };
        if (this is { ParentRunId: { } parentId, StepId: { } stepId })
        {
            properties["ParentRunId"] = parentId;
            properties["StepId"] = stepId;
        }

        return properties;
    }
}
