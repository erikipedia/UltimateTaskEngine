namespace UltimateTaskEngine;

/// <summary>How a run ended.</summary>
/// <param name="State">The final state.</param>
/// <param name="Output">The output. Only set if the run succeeded and has one.</param>
/// <param name="Error">The exception that ended the run, if one did.</param>
public sealed record TaskRunResult(TaskRunState State, object? Output, Exception? Error)
{
    /// <summary>Whether the run succeeded.</summary>
    public bool Succeeded => State == TaskRunState.Succeeded;

    /// <summary>Why a pipeline that succeeded has no output, or null if it has one.</summary>
    public string? NoOutputReason { get; internal init; }

    /// <summary>Gets the output, or throws if there is none.</summary>
    /// <typeparam name="TOut">The output type.</typeparam>
    /// <returns>The output.</returns>
    /// <exception cref="InvalidOperationException">
    /// The run didn't succeed, in which case the inner exception is <see cref="Error"/>, or it's a pipeline
    /// without an output.
    /// </exception>
    public TOut GetOutput<TOut>() => (Succeeded, NoOutputReason) switch
    {
        (false, _) => throw new InvalidOperationException($"The run has no output because it ended as {State}.", Error),
        (true, { } reason) => throw new InvalidOperationException($"The pipeline has no output. {reason}"),
        _ => (TOut)Output!,
    };
}
