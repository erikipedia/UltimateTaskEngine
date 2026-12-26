namespace UltimateTaskEngine;

/// <summary>A pipeline run failed because one of its steps did.</summary>
public sealed class PipelineStepException : Exception
{
    internal PipelineStepException(string stepId, TaskRunState state, Exception? innerException)
        : base($"Step '{stepId}' ended as {state}.", innerException)
    {
        StepId = stepId;
        State = state;
    }

    /// <summary>The step that failed first.</summary>
    public string StepId { get; }

    /// <summary>How that step ended.</summary>
    public TaskRunState State { get; }
}
