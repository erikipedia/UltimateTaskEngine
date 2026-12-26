using Microsoft.Extensions.DependencyInjection;

namespace UltimateTaskEngine;

/// <summary>Lets an application serve as a worker process for its own engine or agent.</summary>
/// <remarks>
/// The engine or agent starts the application a second time to execute tasks whose policy is
/// <see cref="WorkerKind.ChildProcess"/>. So the application must check <see cref="IsCurrent"/> first thing
/// after building its services, before it starts any work of its own:
/// <code>
/// if (WorkerProcess.IsCurrent)
/// {
///     await WorkerProcess.RunAsync(services);
///     return;
/// }
/// </code>
/// </remarks>
public static class WorkerProcess
{
    internal const string PipeVariable = "ULTIMATETASKENGINE_WORKER_PIPE";

    private static readonly string? PipeName = TakePipeName();

    /// <summary>Whether an engine started this process to execute tasks.</summary>
    public static bool IsCurrent => PipeName is not null;

    /// <summary>
    /// Executes tasks for the engine that started this process. Returns when the engine has no more work.
    /// If the engine disappears, this ends the process at once, so that no worker is left behind.
    /// </summary>
    /// <param name="services">The application's services, with the same tasks and policies as in the engine's process.</param>
    /// <returns>A task that completes when the process should end.</returns>
    /// <exception cref="InvalidOperationException">This process wasn't started by an engine.</exception>
    public static Task RunAsync(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return PipeName is null
            ? throw new InvalidOperationException($"This process isn't a worker. Check {nameof(WorkerProcess)}.{nameof(IsCurrent)} first.")
            : ActivatorUtilities.CreateInstance<WorkerProcessHost>(
                services, services.GetRequiredService<TaskEngineBuilder>().Options.WorkerProcesses).RunAsync(PipeName);
    }

    private static string? TakePipeName()
    {
        var name = Environment.GetEnvironmentVariable(PipeVariable);

        // Otherwise programs started by a task would inherit it and take themselves for workers.
        Environment.SetEnvironmentVariable(PipeVariable, null);
        return string.IsNullOrEmpty(name) ? null : name;
    }
}
