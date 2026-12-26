namespace UltimateTaskEngine;

/// <summary>A place where tasks execute. Queueing, limits and retries are the <see cref="Dispatcher"/>'s job.</summary>
internal interface IWorker
{
    /// <summary>
    /// Whether the worker can end a task that ignores cancellation. If so, an attempt always ends within
    /// the grace period after <c>either</c> is cancelled.
    /// </summary>
    bool CanKill { get; }

    /// <summary>Makes one attempt at a run that is in the state Assigned. Never throws.</summary>
    /// <param name="entry">The run.</param>
    /// <param name="timeout">Cancelled when the time limit has passed.</param>
    /// <param name="either">Cancelled when the time limit has passed or the run is cancelled.</param>
    Task<AttemptOutcome> AttemptAsync(TaskRunEntry entry, CancellationToken timeout, CancellationToken either);
}

/// <summary>How one attempt ended.</summary>
internal sealed record AttemptOutcome(
    TaskRunState State, string? Reason = null, Exception? Error = null, object? Output = null)
{
    /// <summary>Whether the error is worth another attempt. Null means the dispatcher has to ask the policy.</summary>
    public bool? WorthRetrying { get; init; }

    public static AttemptOutcome CannotExecute { get; } = new(TaskRunState.CannotExecute, "The task said it can't run.");

    public static AttemptOutcome Cancelled(TaskRunEntry entry) => new(TaskRunState.Cancelled, entry.CancelReason);

    public static AttemptOutcome TimedOut(TaskRunEntry entry, Exception? inner = null) => new(
        TaskRunState.TimedOut,
        Error: new TimeoutException($"The task took longer than its time limit of {entry.Descriptor.Policy.Timeout}.", inner));

    public static AttemptOutcome FromError(TaskRunEntry entry, Exception error, CancellationToken timeout) => error switch
    {
        WorkerLostException { IsSafeToRetry: false } =>
            (timeout.IsCancellationRequested ? TimedOut(entry, error) : new(TaskRunState.WorkerLost, Error: error)) with { WorthRetrying = false },
        OperationCanceledException when entry.CancellationToken.IsCancellationRequested => Cancelled(entry),

        // Whatever it threw, the time limit is the likely cause. Some libraries wrap cancellation in their own errors.
        _ when timeout.IsCancellationRequested => TimedOut(entry, error),
        OutOfMemoryException => new(TaskRunState.OutOfMemory, Error: error),
        WorkerLostException => new(TaskRunState.WorkerLost, Error: error),
        _ => new(TaskRunState.Failed, Error: error),
    };
}
