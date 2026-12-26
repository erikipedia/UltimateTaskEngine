using System.Collections.Frozen;
using static UltimateTaskEngine.TaskRunState;

namespace UltimateTaskEngine;

/// <summary>The rules for moving between <see cref="TaskRunState"/> values.</summary>
public static class TaskRunLifecycle
{
    // A state with no entry here is final.
    private static readonly FrozenDictionary<TaskRunState, TaskRunState[]> Allowed =
        new Dictionary<TaskRunState, TaskRunState[]>
        {
            // Straight to WaitingForChildren: a pipeline's own run does no work, so it never needs a worker.
            [Created] = [Queued, WaitingForChildren, Skipped, Cancelled],
            [Queued] = [Assigned, WaitingForResources, Cancelled],
            [WaitingForResources] = [Queued, Cancelled],

            // Back to Queued: the worker gave the run up before starting it.
            // The failures: creating the task or its input can fail too.
            [Assigned] =
            [
                Running, Queued, WaitingForRetry, CannotExecute, Failed, TimedOut, OutOfMemory, WorkerLost, Fatal, Cancelled,
            ],
            [Running] =
            [
                WaitingForChildren, WaitingForRetry, Succeeded, Failed, TimedOut, OutOfMemory, WorkerLost, Fatal, Cancelled,
            ],
            [WaitingForChildren] = [WaitingForRetry, Succeeded, Failed, TimedOut, Cancelled],
            [WaitingForRetry] = [Queued, Cancelled],
        }.ToFrozenDictionary();

    /// <summary>Says whether a run may move directly from one state to another.</summary>
    /// <param name="from">The current state.</param>
    /// <param name="to">The proposed state.</param>
    /// <returns><see langword="true"/> if the move is allowed.</returns>
    public static bool CanTransition(TaskRunState from, TaskRunState to) =>
        Allowed.TryGetValue(from, out var next) && next.Contains(to);

    /// <summary>Says whether a state is final, so the run will never change again.</summary>
    /// <param name="state">The state to check.</param>
    /// <returns><see langword="true"/> if the state is final.</returns>
    public static bool IsFinal(TaskRunState state) => !Allowed.ContainsKey(state);
}
