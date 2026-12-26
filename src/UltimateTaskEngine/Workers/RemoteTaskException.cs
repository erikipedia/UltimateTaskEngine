namespace UltimateTaskEngine;

/// <summary>A task in another process threw an exception. Stands in for the original, which stays there.</summary>
public sealed class RemoteTaskException : Exception
{
    private readonly string _details;

    internal RemoteTaskException(TaskError error)
        : base(error.Message)
    {
        OriginalType = error.Type;
        _details = error.Details;
    }

    /// <summary>The full type name of the original exception.</summary>
    public string OriginalType { get; }

    /// <summary>Returns the original exception's text, including its stack trace and inner exceptions.</summary>
    /// <returns>The text.</returns>
    public override string ToString() => $"{GetType()}: a task in another process failed.{Environment.NewLine}---> {_details}";
}
