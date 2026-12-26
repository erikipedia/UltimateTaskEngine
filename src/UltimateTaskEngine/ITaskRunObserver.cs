namespace UltimateTaskEngine;

/// <summary>Is told about every state change of every run. Register implementations as services.</summary>
/// <remarks>
/// Called on the thread that made the change, so return quickly. Calls for different runs can overlap.
/// An exception thrown here is logged and doesn't affect the run.
/// </remarks>
public interface ITaskRunObserver
{
    /// <summary>Called after a run changes state.</summary>
    /// <param name="run">The run.</param>
    /// <param name="transition">The change.</param>
    void OnTransition(TaskRun run, TaskRunTransition transition);
}
