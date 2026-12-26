using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;

namespace UltimateTaskEngine;

/// <summary>The task types an engine knows, by name. Read-only once built.</summary>
public sealed class TaskRegistry
{
    private readonly FrozenDictionary<string, TaskDescriptor> _descriptors;

    internal TaskRegistry(IEnumerable<TaskDescriptor> descriptors) =>
        _descriptors = descriptors.ToFrozenDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);

    /// <summary>Every registered task type.</summary>
    public IReadOnlyCollection<TaskDescriptor> Descriptors => _descriptors.Values;

    /// <summary>Looks up a task type.</summary>
    /// <param name="name">The registered name. Case is ignored.</param>
    /// <param name="descriptor">The task type, if found.</param>
    /// <returns><see langword="true"/> if the name is registered.</returns>
    public bool TryGet(string name, [NotNullWhen(true)] out TaskDescriptor? descriptor) =>
        _descriptors.TryGetValue(name, out descriptor);

    /// <summary>Looks up a task type, or throws if there is none.</summary>
    /// <param name="name">The registered name. Case is ignored.</param>
    /// <returns>The task type.</returns>
    /// <exception cref="KeyNotFoundException">No task type has that name.</exception>
    public TaskDescriptor Get(string name) => TryGet(name, out var descriptor)
        ? descriptor
        : throw new KeyNotFoundException($"No task type named '{name}' is registered.");
}
