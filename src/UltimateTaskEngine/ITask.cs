namespace UltimateTaskEngine;

/// <summary>One small unit of work with a declared input and output type.</summary>
/// <remarks>
/// A task knows nothing about queues or workers. A new instance is created for every run, with its
/// constructor arguments supplied by dependency injection.
/// </remarks>
/// <typeparam name="TIn">The input type. Use <see cref="None"/> if the task takes no input.</typeparam>
/// <typeparam name="TOut">The output type. Use <see cref="None"/> if the task returns nothing.</typeparam>
public interface ITask<in TIn, TOut>
{
    /// <summary>Says whether the task can run right now. Called once, just before execution.</summary>
    /// <param name="context">Details of the current run.</param>
    /// <returns><see langword="false"/> to end the run as <see cref="TaskRunState.CannotExecute"/>.</returns>
    bool CanExecute(TaskContext context) => true;

    /// <summary>Does the work.</summary>
    /// <param name="input">The input value.</param>
    /// <param name="context">Details of the current run.</param>
    /// <param name="cancellationToken">Cancelled when the run should stop. Tasks must honor it.</param>
    /// <returns>The output value.</returns>
    Task<TOut> ExecuteAsync(TIn input, TaskContext context, CancellationToken cancellationToken);
}
