using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace UltimateTaskEngine;

/// <summary>Registers task types and settings while an application starts up.</summary>
public sealed class TaskEngineBuilder
{
    private readonly Dictionary<string, TaskDescriptor> _descriptors = new(StringComparer.OrdinalIgnoreCase);

    private readonly List<(string TaskType, Action<TaskPolicy> Configure)> _policies = [];

    internal TaskEngineBuilder(IServiceCollection services) => Services = services;

    /// <summary>The application's services, for registering what tasks depend on.</summary>
    public IServiceCollection Services { get; }

    /// <summary>Engine settings.</summary>
    public TaskEngineOptions Options { get; } = new();

    /// <summary>Registers one task type.</summary>
    /// <typeparam name="TTask">A class with a <see cref="TaskTypeAttribute"/> that implements <see cref="ITask{TIn, TOut}"/>.</typeparam>
    /// <param name="configure">Changes the type's policy, starting from <see cref="TaskEngineOptions.DefaultPolicy"/>.</param>
    /// <returns>This builder.</returns>
    public TaskEngineBuilder AddTask<TTask>(Action<TaskPolicy>? configure = null)
        where TTask : class
    {
        var descriptor = AddTask(typeof(TTask));
        return configure is null ? this : ConfigureTask(descriptor.Name, configure);
    }

    /// <summary>Changes the policy of a task type, which can be registered before or after this call.</summary>
    /// <param name="taskType">The registered name of the task type.</param>
    /// <param name="configure">Changes the policy, starting from <see cref="TaskEngineOptions.DefaultPolicy"/>.</param>
    /// <returns>This builder.</returns>
    public TaskEngineBuilder ConfigureTask(string taskType, Action<TaskPolicy> configure)
    {
        ArgumentNullException.ThrowIfNull(taskType);
        ArgumentNullException.ThrowIfNull(configure);
        _policies.Add((taskType, configure));
        return this;
    }

    /// <summary>Registers every class in an assembly that has a <see cref="TaskTypeAttribute"/>.</summary>
    /// <param name="assembly">The assembly to scan.</param>
    /// <returns>This builder.</returns>
    public TaskEngineBuilder AddTasksFrom(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        foreach (var type in assembly.GetTypes().Where(t => t.IsDefined(typeof(TaskTypeAttribute), inherit: false)))
        {
            AddTask(type);
        }

        return this;
    }

    internal TaskRegistry BuildRegistry()
    {
        foreach (var descriptor in _descriptors.Values)
        {
            descriptor.Policy = Options.DefaultPolicy.Copy();
        }

        foreach (var (taskType, configure) in _policies)
        {
            if (!_descriptors.TryGetValue(taskType, out var descriptor))
            {
                throw new InvalidOperationException($"A policy is set for task type '{taskType}', but no such type is registered.");
            }

            configure(descriptor.Policy);
        }

        foreach (var descriptor in _descriptors.Values)
        {
            descriptor.Policy.Validate(descriptor.Name);
        }

        return new TaskRegistry(_descriptors.Values);
    }

    private TaskDescriptor AddTask(Type implementationType)
    {
        var descriptor = TaskDescriptor.Create(implementationType);
        if (_descriptors.TryGetValue(descriptor.Name, out var existing))
        {
            // The same class twice is harmless, for example once by hand and once by assembly scan.
            return existing.ImplementationType == implementationType
                ? existing
                : throw new InvalidOperationException(
                    $"Two task types are named '{descriptor.Name}': '{existing.ImplementationType}' and '{implementationType}'.");
        }

        _descriptors.Add(descriptor.Name, descriptor);
        Services.TryAddTransient(implementationType);
        return descriptor;
    }
}
