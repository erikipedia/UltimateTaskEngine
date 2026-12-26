using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine;

/// <summary>Takes ready runs off the queue, gives them to workers and applies their policies.</summary>
/// <param name="queue">The ready runs.</param>
/// <param name="requeue">Queues a run that is in the given state. Returns false if it was cancelled meanwhile.</param>
/// <param name="onFatal">Called after a run ends as <see cref="TaskRunState.Fatal"/>.</param>
/// <param name="tracker">Changes the runs' states.</param>
/// <param name="workers">Where tasks can execute.</param>
/// <param name="gracePeriod">How long a task gets to return after its time limit.</param>
/// <param name="time">The clock.</param>
/// <param name="logger">The logger.</param>
internal sealed partial class Dispatcher(
    ChannelReader<TaskRunEntry> queue,
    Func<TaskRunEntry, TaskRunState, bool> requeue,
    Action<TaskRun, Exception> onFatal,
    RunTracker tracker,
    IReadOnlyDictionary<WorkerKind, IWorker> workers,
    TimeSpan gracePeriod,
    TimeProvider time,
    ILogger<Dispatcher> logger)
{
    private readonly Dictionary<TaskDescriptor, ConcurrencyLimiter> _limiters = [];
    private int _abandoned;

    /// <summary>Tasks whose runs have timed out but that are still executing, because they ignore cancellation.</summary>
    public int AbandonedCount => Volatile.Read(ref _abandoned);

    /// <summary>Runs until the queue is closed and empty.</summary>
    public Task RunAsync(int slots, IEnumerable<TaskDescriptor> taskTypes)
    {
        foreach (var type in taskTypes)
        {
            if (type.Policy.MaxConcurrent is { } limit)
            {
                _limiters.Add(type, new ConcurrencyLimiter(limit));
            }
        }

        return Task.WhenAll(Enumerable.Range(0, slots).Select(_ => Task.Run(RunSlotAsync)));
    }

    private async Task RunSlotAsync()
    {
        await foreach (var entry in queue.ReadAllAsync().ConfigureAwait(false))
        {
            var limiter = _limiters.GetValueOrDefault(entry.Descriptor);
            if (limiter is not null && !entry.HasPermit && !TryGetPermit(entry, limiter))
            {
                continue;
            }

            // False means the run was cancelled while it waited.
            if (tracker.TryMove(entry, TaskRunState.Queued, TaskRunState.Assigned))
            {
                await ExecuteAsync(entry).ConfigureAwait(false);
            }

            if (limiter is not null)
            {
                ReleasePermit(limiter);
            }
        }
    }

    /// <summary>Returns false if the run was put in line, or cancelled.</summary>
    private bool TryGetPermit(TaskRunEntry entry, ConcurrencyLimiter limiter)
    {
        while (!limiter.TryEnter())
        {
            // The state changes first, so whoever takes the run out of line finds it in the right one.
            if (!tracker.TryMove(
                    entry, TaskRunState.Queued, TaskRunState.WaitingForResources, "Its type is at its concurrency limit.")
                || limiter.TryWait(entry)
                || !tracker.TryMove(entry, TaskRunState.WaitingForResources, TaskRunState.Queued))
            {
                return false;
            }
        }

        return true;
    }

    private void ReleasePermit(ConcurrencyLimiter limiter)
    {
        while (limiter.Release() is { } next)
        {
            next.HasPermit = true;
            if (requeue(next, TaskRunState.WaitingForResources))
            {
                return;
            }

            // It was cancelled while it waited, so its permit goes to the one after it.
        }
    }

    private async Task ExecuteAsync(TaskRunEntry entry)
    {
        var worker = workers[entry.Descriptor.Policy.Worker];
        var limit = entry.Descriptor.Policy.Timeout;
        using var timeout = new CancellationTokenSource(limit ?? Timeout.InfiniteTimeSpan, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(entry.CancellationToken, timeout.Token);

        // On its own thread, so that even a task that blocks can be given up on.
        var attempt = Task.Run(() => worker.AttemptAsync(entry, timeout.Token, either.Token));
        if (limit is null || worker.CanKill)
        {
            End(entry, await attempt.ConfigureAwait(false));
            return;
        }

        try
        {
            End(entry, await attempt.WaitAsync(limit.Value + gracePeriod, time).ConfigureAwait(false));
        }
        catch (TimeoutException)
        {
            // The task is still executing, so a retry could run two copies at once.
            Interlocked.Increment(ref _abandoned);
            LogAbandoned(entry.Run.Id, entry.Run.TaskType, limit.Value, gracePeriod);
            End(
                entry,
                entry.CancellationToken.IsCancellationRequested
                    ? AttemptOutcome.Cancelled(entry)
                    : AttemptOutcome.TimedOut(entry) with { WorthRetrying = false });
            await attempt.ConfigureAwait(false);
            Interlocked.Decrement(ref _abandoned);
            LogReturned(entry.Run.Id, entry.Run.TaskType);
        }
    }

    /// <summary>Decides what an attempt's outcome means for the run.</summary>
    private void End(TaskRunEntry entry, AttemptOutcome outcome)
    {
        var policy = entry.Descriptor.Policy;
        var cancelled = entry.CancellationToken.IsCancellationRequested;
        if (outcome.Error is not { } error || cancelled)
        {
            Move(entry, outcome.State, outcome.Reason, outcome.Error, outcome.Output);
        }
        else if (entry.Run.Attempts < policy.MaxAttempts
            && (outcome.WorthRetrying ?? policy.IsWorthRetrying(error, entry.Run.Id, entry.Run.TaskType, logger)))
        {
            var delay = policy.DelayAfter(entry.Run.Attempts);
            Move(
                entry,
                TaskRunState.WaitingForRetry,
                $"Attempt {entry.Run.Attempts} of {policy.MaxAttempts} ended as {outcome.State}. Next one in {delay}. {error.Message}",
                error);
            _ = RetryAsync(entry, delay);
        }
        else if (policy.OnFailure == FailureAction.StopEngine)
        {
            Move(entry, TaskRunState.Fatal, $"Ended as {outcome.State}. {error.Message}", error);
            onFatal(entry.Run, error);
        }
        else
        {
            Move(entry, outcome.State, error.Message, error);
        }
    }

    private async Task RetryAsync(TaskRunEntry entry, TimeSpan delay)
    {
        // Also covers cancellation that arrived just before the run moved to WaitingForRetry.
        await Task.Delay(delay, time, entry.CancellationToken)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (entry.CancellationToken.IsCancellationRequested)
        {
            tracker.Cancel(entry, entry.CancelReason);
        }
        else
        {
            entry.HasPermit = false;
            requeue(entry, TaskRunState.WaitingForRetry);
        }
    }

    private void Move(TaskRunEntry entry, TaskRunState to, string? reason, Exception? error, object? output = null)
    {
        // Only repeats if an abandoned task moves from Assigned to Running at this very moment.
        while (!tracker.TryMove(entry, entry.Run.State, to, reason, error, output))
        {
        }
    }

    [LoggerMessage(EventId = 20, Level = LogLevel.Critical, Message = "Run {RunId} ({TaskType}) is still executing {GracePeriod} after its time limit of {Limit}. It keeps its worker slot until it returns.")]
    private partial void LogAbandoned(Guid runId, string taskType, TimeSpan limit, TimeSpan gracePeriod);

    [LoggerMessage(EventId = 21, Level = LogLevel.Warning, Message = "Run {RunId} ({TaskType}) finally returned long after its time limit. Its worker slot is free again.")]
    private partial void LogReturned(Guid runId, string taskType);
}
