using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using UltimateTaskEngine;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Adds the task engine to an application's services.</summary>
public static class TaskEngineServiceCollectionExtensions
{
    /// <summary>Adds the task engine. Safe to call more than once; the registrations add up.</summary>
    /// <param name="services">The application's services. Logging must also be registered.</param>
    /// <param name="configure">Registers task types and changes settings.</param>
    /// <returns>The same services.</returns>
    public static IServiceCollection AddUltimateTaskEngine(
        this IServiceCollection services, Action<TaskEngineBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var builder = services
            .Select(s => s.ServiceType == typeof(TaskEngineBuilder) ? s.ImplementationInstance : null)
            .OfType<TaskEngineBuilder>()
            .FirstOrDefault();
        if (builder is null)
        {
            builder = new TaskEngineBuilder(services);
            services.AddSingleton(builder);
            services.TryAddSingleton(TimeProvider.System);
            services.AddSingleton(_ => builder.BuildRegistry());
            services.AddSingleton(provider => new TaskEngine(
                provider.GetRequiredService<TaskRegistry>(),
                provider.GetRequiredService<IServiceScopeFactory>(),
                provider.GetServices<ITaskRunObserver>(),
                builder.Options,
                provider.GetRequiredService<TimeProvider>(),
                provider.GetRequiredService<ILoggerFactory>()));
        }

        configure(builder);
        return services;
    }

    /// <summary>
    /// Makes this application an agent: a <see cref="TaskAgent"/> that runs tasks for an engine elsewhere. Register
    /// its task types with <see cref="AddUltimateTaskEngine"/> first. Run it with
    /// <see cref="TaskAgent.RunAsync"/>, or as a hosted service with the hosting package.
    /// </summary>
    /// <param name="services">The application's services.</param>
    /// <param name="configure">Says where the server is and who this agent is.</param>
    /// <returns>The same services.</returns>
    public static IServiceCollection AddTaskEngineAgent(this IServiceCollection services, Action<AgentOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        var builder = services
            .Select(s => s.ServiceType == typeof(TaskEngineBuilder) ? s.ImplementationInstance : null)
            .OfType<TaskEngineBuilder>()
            .FirstOrDefault()
            ?? throw new InvalidOperationException("Call AddUltimateTaskEngine first, to register the agent's task types.");
        var options = new AgentOptions();
        configure(options);
        options.Validate();
        services.AddSingleton(provider => new TaskAgent(
            options,
            provider.GetRequiredService<TaskRegistry>(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            builder.Options,
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILoggerFactory>(),
            provider.GetService<IMachineProbe>()));
        return services;
    }
}
