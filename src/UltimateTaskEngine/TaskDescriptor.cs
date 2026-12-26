using System.Reflection;

namespace UltimateTaskEngine;

/// <summary>Describes one registered task type.</summary>
public sealed class TaskDescriptor
{
    private static readonly MethodInfo CanExecuteMethod =
        typeof(TaskDescriptor).GetMethod(nameof(CanExecuteCore), BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly MethodInfo ExecuteMethod =
        typeof(TaskDescriptor).GetMethod(nameof(ExecuteCoreAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    private TaskDescriptor(string name, Type implementationType, Type inputType, Type outputType)
    {
        Name = name;
        ImplementationType = implementationType;
        InputType = inputType;
        OutputType = outputType;

        // Bound once here, so running a task needs no reflection.
        CanExecute = CanExecuteMethod.MakeGenericMethod(inputType, outputType)
            .CreateDelegate<Func<object, TaskContext, bool>>();
        ExecuteAsync = ExecuteMethod.MakeGenericMethod(inputType, outputType)
            .CreateDelegate<Func<object, object?, TaskContext, CancellationToken, Task<object?>>>();
    }

    /// <summary>The registered type name.</summary>
    public string Name { get; }

    /// <summary>The class that implements the task.</summary>
    public Type ImplementationType { get; }

    /// <summary>The declared input type.</summary>
    public Type InputType { get; }

    /// <summary>The declared output type.</summary>
    public Type OutputType { get; }

    /// <summary>This type's settings. Set when the registry is built, and not changed after that.</summary>
    internal TaskPolicy Policy { get; set; } = new();

    internal Func<object, TaskContext, bool> CanExecute { get; }

    internal Func<object, object?, TaskContext, CancellationToken, Task<object?>> ExecuteAsync { get; }

    /// <summary>Says whether a value can be passed to this task as input.</summary>
    /// <param name="input">The value to check.</param>
    /// <returns><see langword="true"/> if the value fits <see cref="InputType"/>.</returns>
    public bool AcceptsInput(object? input) => Accepts(InputType, input);

    internal static bool Accepts(Type type, object? value) => value is null
        ? !type.IsValueType || Nullable.GetUnderlyingType(type) is not null
        : type.IsInstanceOfType(value);

    internal static TaskDescriptor Create(Type implementationType)
    {
        if (!implementationType.IsClass || implementationType.IsAbstract || implementationType.ContainsGenericParameters)
        {
            throw new ArgumentException(
                $"'{implementationType}' can't be a task: it must be a concrete, non-generic class.", nameof(implementationType));
        }

        var name = implementationType.GetCustomAttribute<TaskTypeAttribute>()?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException(
                $"'{implementationType}' needs a [TaskType(\"name\")] attribute with a non-empty name.", nameof(implementationType));
        }

        var contracts = implementationType.GetInterfaces()
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ITask<,>))
            .ToArray();
        if (contracts.Length != 1)
        {
            throw new ArgumentException(
                $"'{implementationType}' must implement ITask<TIn, TOut> exactly once, but implements it {contracts.Length} times.",
                nameof(implementationType));
        }

        var types = contracts[0].GetGenericArguments();
        return new TaskDescriptor(name, implementationType, types[0], types[1]);
    }

    private static bool CanExecuteCore<TIn, TOut>(object task, TaskContext context) =>
        ((ITask<TIn, TOut>)task).CanExecute(context);

    private static async Task<object?> ExecuteCoreAsync<TIn, TOut>(
        object task, object? input, TaskContext context, CancellationToken cancellationToken) =>
        await ((ITask<TIn, TOut>)task).ExecuteAsync((TIn)input!, context, cancellationToken).ConfigureAwait(false);
}
