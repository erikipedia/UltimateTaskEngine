using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine;

/// <summary>Executes tasks in the engine's own process.</summary>
internal sealed class InProcessWorker(RunTracker tracker, IServiceScopeFactory scopes, ILoggerFactory loggers) : IWorker
{
    public bool CanKill => false;

    public async Task<AttemptOutcome> AttemptAsync(TaskRunEntry entry, CancellationToken timeout, CancellationToken either)
    {
        var run = RunInfo.Of(entry.Run);
        var logger = loggers.CreateLogger(entry.Descriptor.ImplementationType);
        using var logScope = logger.BeginScope(run.LogProperties());
        try
        {
            var (executed, output) = await TaskInvoker.InvokeAsync(
                scopes, entry.Descriptor, new TaskContext(run, logger), entry.GetInput, OnStarting, either).ConfigureAwait(false);
            return executed ? new AttemptOutcome(TaskRunState.Succeeded, Output: output) : AttemptOutcome.CannotExecute;
        }
        catch (Exception exception)
        {
            return AttemptOutcome.FromError(entry, exception, timeout);
        }

        Task OnStarting()
        {
            tracker.TryMove(entry, TaskRunState.Assigned, TaskRunState.Running);
            return Task.CompletedTask;
        }
    }
}
