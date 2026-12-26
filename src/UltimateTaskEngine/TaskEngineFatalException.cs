namespace UltimateTaskEngine;

/// <summary>The engine stopped because a task whose policy is <see cref="FailureAction.StopEngine"/> failed.</summary>
public sealed class TaskEngineFatalException : Exception
{
    internal TaskEngineFatalException(TaskRun run, Exception innerException)
        : base($"The engine stopped because run {run.Id} of '{run.TaskType}' failed. {innerException.Message}", innerException) =>
        Run = run;

    /// <summary>The run that stopped the engine.</summary>
    public TaskRun Run { get; }
}
