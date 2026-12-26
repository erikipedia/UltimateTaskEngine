namespace UltimateTaskEngine;

/// <summary>Where a task run is in its lifecycle.</summary>
public enum TaskRunState
{
    /// <summary>The run exists but isn't in the queue yet.</summary>
    Created,

    /// <summary>Ready to run, waiting for a worker.</summary>
    Queued,

    /// <summary>Held back until a resource or concurrency limit allows it.</summary>
    WaitingForResources,

    /// <summary>A worker has taken the run but hasn't started the task.</summary>
    Assigned,

    /// <summary>The task is executing.</summary>
    Running,

    /// <summary>The run has no work of its own left; its child runs aren't all done.</summary>
    WaitingForChildren,

    /// <summary>An attempt failed and another is due.</summary>
    WaitingForRetry,

    /// <summary>Finished: the task returned a result.</summary>
    Succeeded,

    /// <summary>Finished: a pipeline step that didn't run, because of its condition or because it depends on a skipped step.</summary>
    Skipped,

    /// <summary>Finished: the task threw an exception.</summary>
    Failed,

    /// <summary>Finished: the run was cancelled.</summary>
    Cancelled,

    /// <summary>Finished: the task said it can't run.</summary>
    CannotExecute,

    /// <summary>Finished: the task ran longer than allowed.</summary>
    TimedOut,

    /// <summary>Finished: the task ran out of memory.</summary>
    OutOfMemory,

    /// <summary>Finished: the worker died or stopped responding.</summary>
    WorkerLost,

    /// <summary>Finished: a failure serious enough to stop more than this run.</summary>
    Fatal,
}
