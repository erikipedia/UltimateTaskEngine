using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine.Hosting;

/// <summary>Adds an agent that runs with the application.</summary>
public static class TaskAgentServiceCollectionExtensions
{
    /// <summary>
    /// Runs this application as an agent for an engine elsewhere: it connects when the application starts,
    /// reconnects whenever it must, and on shutdown takes no more work and lets running tasks finish within the
    /// host's shutdown time. Register the agent's task types with <c>AddUltimateTaskEngine</c> first. If the
    /// server rejects the agent, the application stops with exit code 1.
    /// </summary>
    /// <param name="services">The application's services.</param>
    /// <param name="configure">Says where the server is and who this agent is.</param>
    /// <returns>The same services.</returns>
    public static IServiceCollection AddTaskAgentService(this IServiceCollection services, Action<AgentOptions> configure)
    {
        services.AddTaskEngineAgent(configure);
        services.AddHostedService<TaskAgentService>();
        return services;
    }
}

/// <summary>Runs a <see cref="TaskAgent"/> while the application runs.</summary>
internal sealed partial class TaskAgentService(
    TaskAgent agent, IHostApplicationLifetime lifetime, ILogger<TaskAgentService> logger) : BackgroundService
{
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // Let what's running finish, as long as the host allows.
        await agent.DrainAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await agent.RunAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
        {
            LogStopping(exception);
            Environment.ExitCode = 1;
            lifetime.StopApplication();
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Critical, Message = "The agent can't run, so the application stops.")]
    private partial void LogStopping(Exception exception);
}
