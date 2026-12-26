using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine;

/// <summary>
/// The worker processes of an engine or an agent. They're started when needed, execute one task at a time, and
/// are reused while they're healthy and haven't had their number of tasks.
/// </summary>
internal sealed class ChildProcessPool(
    TaskRegistry registry, WorkerProcessOptions options, TimeSpan gracePeriod, TimeProvider time, ILoggerFactory loggers)
{
    private readonly Lock _gate = new();
    private readonly List<ChildProcess> _idle = [];
    private readonly HashSet<Task> _retiring = [];
    private bool _stopped;

    /// <summary>
    /// Executes one task. If it doesn't end within the grace period after cancellation, its process is killed.
    /// </summary>
    /// <exception cref="WorkerLostException">The process couldn't be started, or ended first.</exception>
    /// <exception cref="OperationCanceledException">Cancelled before it started, or killed after it was cancelled.</exception>
    public async Task<TaskEnded> ExecuteAsync(
        RunTask task, Action onStarted, TimeSpan grace, CancellationToken cancellationToken)
    {
        var process = TakeIdle()
            ?? await ChildProcess.StartAsync(
                options,
                registry.Descriptors.Where(d => d.Policy.Worker == WorkerKind.ChildProcess).Select(TaskSignature.Of),
                time,
                loggers,
                cancellationToken).ConfigureAwait(false);
        TaskEnded? ended = null;
        try
        {
            ended = await process.ExecuteAsync(task, onStarted, grace, cancellationToken).ConfigureAwait(false);
            return ended;
        }
        finally
        {
            // A process that ran out of memory may be damaged in ways that don't show.
            await ReturnAsync(process, isHealthy: ended is { State: not TaskRunState.OutOfMemory }).ConfigureAwait(false);
        }
    }

    /// <summary>Ends every process. Call when nothing is running any more.</summary>
    public async Task StopAsync()
    {
        ChildProcess[] idle;
        Task[] retiring;
        lock (_gate)
        {
            _stopped = true;
            idle = [.. _idle];
            _idle.Clear();
            retiring = [.. _retiring];
        }

        await Task.WhenAll([.. idle.Select(process => process.StopAsync(gracePeriod)), .. retiring]).ConfigureAwait(false);
    }

    private ChildProcess? TakeIdle()
    {
        lock (_gate)
        {
            // The most recently used one first. Those that ended while idle are dropped.
            while (_idle.Count > 0)
            {
                var process = _idle[^1];
                _idle.RemoveAt(_idle.Count - 1);
                if (!process.Ended.IsCompleted)
                {
                    return process;
                }
            }

            return null;
        }
    }

    private async Task ReturnAsync(ChildProcess process, bool isHealthy)
    {
        lock (_gate)
        {
            if (isHealthy && !_stopped)
            {
                if (options.MaxTasksPerProcess is not { } most || process.TaskCount < most)
                {
                    _idle.Add(process);
                    return;
                }

                // Not waited for, because the task's result is ready and ending a process takes a moment.
                var ending = process.StopAsync(gracePeriod);
                _retiring.Add(ending);
                _ = ending.ContinueWith(
                    task =>
                    {
                        lock (_gate)
                        {
                            _retiring.Remove(task);
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default);
                return;
            }
        }

        await process.StopAsync(gracePeriod).ConfigureAwait(false);
    }
}
