using System.Text.Json;

namespace UltimateTaskEngine;

/// <summary>Executes the engine's tasks in separate processes.</summary>
internal sealed class ChildProcessWorker(
    RunTracker tracker, ChildProcessPool processes, JsonSerializerOptions json, TimeSpan gracePeriod) : IWorker
{
    public bool CanKill => true;

    public async Task<AttemptOutcome> AttemptAsync(TaskRunEntry entry, CancellationToken timeout, CancellationToken either)
    {
        try
        {
            either.ThrowIfCancellationRequested();
            var input = JsonSerializer.SerializeToElement(entry.GetInput(), entry.Descriptor.InputType, json);
            var ended = await processes.ExecuteAsync(
                new RunTask(RunInfo.Of(entry.Run), input),
                () => tracker.TryMove(entry, TaskRunState.Assigned, TaskRunState.Running),
                gracePeriod,
                either).ConfigureAwait(false);
            return ended switch
            {
                { State: TaskRunState.Succeeded, Output: var output } => new AttemptOutcome(
                    TaskRunState.Succeeded, Output: output?.Deserialize(entry.Descriptor.OutputType, json)),
                { State: TaskRunState.CannotExecute } => AttemptOutcome.CannotExecute,
                { State: TaskRunState.Cancelled } => throw new OperationCanceledException(either),
                { Error: { } error } => Failure(entry, ended.State, error, timeout),
                _ => throw new InvalidDataException($"The worker process ended the task as {ended.State}, without an error."),
            };
        }
        catch (Exception exception)
        {
            return AttemptOutcome.FromError(entry, exception, timeout);
        }
    }

    private static AttemptOutcome Failure(TaskRunEntry entry, TaskRunState state, TaskError error, CancellationToken timeout)
    {
        var exception = new RemoteTaskException(error);
        return timeout.IsCancellationRequested
            ? AttemptOutcome.FromError(entry, exception, timeout)
            : new AttemptOutcome(state, Error: exception) { WorthRetrying = error.WorthRetrying };
    }
}
