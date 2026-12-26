namespace UltimateTaskEngine;

/// <summary>The process that was executing a task ended, stopped answering or couldn't be started.</summary>
public sealed class WorkerLostException : Exception
{
    internal WorkerLostException(string message, int? exitCode = null, Exception? innerException = null)
        : base(message, innerException) => ExitCode = exitCode;

    /// <summary>The process's exit code, if it ended by itself.</summary>
    public int? ExitCode { get; }

    /// <summary>False if the task may still be running somewhere, so that a retry could do its work twice.</summary>
    internal bool IsSafeToRetry { get; init; } = true;
}
