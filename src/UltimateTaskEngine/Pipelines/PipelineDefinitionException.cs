namespace UltimateTaskEngine;

/// <summary>A pipeline definition is wrong. Lists every problem found, not just the first.</summary>
public sealed class PipelineDefinitionException : Exception
{
    internal PipelineDefinitionException(string? pipeline, IReadOnlyList<string> errors, Exception? innerException = null)
        : base($"Pipeline '{pipeline}' is not valid:{string.Concat(errors.Select(e => $"{Environment.NewLine}- {e}"))}", innerException) =>
        Errors = errors;

    /// <summary>The problems.</summary>
    public IReadOnlyList<string> Errors { get; }
}
