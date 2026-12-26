namespace UltimateTaskEngine;

/// <summary>Lets the caller who submitted a run follow it, wait for it or cancel it.</summary>
public sealed class TaskRunHandle
{
    private readonly Action _cancel;

    internal TaskRunHandle(TaskRun run, Task<TaskRunResult> completion, Action cancel)
    {
        Run = run;
        Completion = completion;
        _cancel = cancel;
    }

    /// <summary>The live record of the run.</summary>
    public TaskRun Run { get; }

    /// <summary>Completes when the run ends, however it ends. It never faults; check the result.</summary>
    public Task<TaskRunResult> Completion { get; }

    /// <summary>
    /// Asks the run to stop. A queued run ends at once; a running task ends when it honors its token.
    /// Does nothing if the run is already over.
    /// </summary>
    public void Cancel() => _cancel();
}
