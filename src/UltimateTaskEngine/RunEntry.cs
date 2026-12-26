namespace UltimateTaskEngine;

/// <summary>Everything the engine holds for one run while it's active.</summary>
internal abstract class RunEntry(TaskRun run)
{
    // Continuations run elsewhere, so a caller's code can't hold up a worker.
    private readonly TaskCompletionSource<TaskRunResult> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Never disposed on purpose: it holds no timer, and a late Cancel() must stay harmless.
    private readonly CancellationTokenSource _cancellation = new();
    private string? _cancelReason;

    public TaskRun Run { get; } = run;

    public CancellationToken CancellationToken => _cancellation.Token;

    /// <summary>Why cancellation was requested. Set before the token is cancelled.</summary>
    public string CancelReason => _cancelReason ?? "Cancellation was requested.";

    public Task<TaskRunResult> Completion => _completion.Task;

    public void RequestCancellation(string reason)
    {
        Interlocked.CompareExchange(ref _cancelReason, reason, null);
        _ = _cancellation.CancelAsync();
    }

    public void Complete(TaskRunResult result) => _completion.TrySetResult(result);
}

/// <summary>A run that a worker executes.</summary>
/// <param name="run">The run's record.</param>
/// <param name="descriptor">The task type.</param>
/// <param name="getInput">Produces the input. Called by the worker, so if it throws, the run fails.</param>
/// <param name="ended">Called once, right after the run ends.</param>
internal sealed class TaskRunEntry(
    TaskRun run, TaskDescriptor descriptor, Func<object?> getInput, Action<TaskRunResult>? ended = null) : RunEntry(run)
{
    public TaskDescriptor Descriptor { get; } = descriptor;

    /// <summary>Whether the run already owns a permit from its type's <see cref="ConcurrencyLimiter"/>.</summary>
    public bool HasPermit { get; set; }

    public object? GetInput() => getInput();

    public void OnEnded(TaskRunResult result) => ended?.Invoke(result);
}
