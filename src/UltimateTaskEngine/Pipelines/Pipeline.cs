using System.Text.Json;

namespace UltimateTaskEngine;

/// <summary>A checked pipeline, ready to run any number of times.</summary>
public sealed class Pipeline
{
    private readonly IReadOnlyList<InputUse> _inputUses;

    internal Pipeline(
        PipelineDefinition definition,
        TaskRegistry registry,
        IReadOnlyList<PipelineNode> nodes,
        int? outputIndex,
        IReadOnlyList<InputUse> inputUses)
    {
        Definition = definition;
        Registry = registry;
        Nodes = nodes;
        OutputIndex = outputIndex;
        _inputUses = inputUses;
    }

    /// <summary>The pipeline's name.</summary>
    public string Name => Definition.Name;

    /// <summary>The definition it was created from.</summary>
    public PipelineDefinition Definition { get; }

    /// <summary>Whether any step uses the pipeline's input. If none does, giving it one is an error.</summary>
    public bool UsesInput => _inputUses.Count > 0;

    internal TaskRegistry Registry { get; }

    internal IReadOnlyList<PipelineNode> Nodes { get; }

    internal int? OutputIndex { get; }

    /// <summary>Checks a definition against the registered task types.</summary>
    /// <param name="definition">The definition.</param>
    /// <param name="registry">The task types the steps may use.</param>
    /// <returns>The pipeline.</returns>
    /// <exception cref="PipelineDefinitionException">
    /// Something is wrong, for example an unknown task type, types that don't fit together or a cycle.
    /// </exception>
    public static Pipeline Create(PipelineDefinition definition, TaskRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(registry);
        return new PipelineCompiler(definition, registry).Compile();
    }

    /// <summary>Whether a step uses this member of the input, something inside it, or a whole that it's part of.</summary>
    internal bool UsesInputMember(params IReadOnlyList<string> member) =>
        _inputUses.Any(use => (use.Members ?? []).Zip(member).All(pair => pair.First.Equals(pair.Second, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Reads text, such as a setting, as the type that the steps need for this member of the input. It stays text
    /// if a step takes text, if the steps need different types, or if the type isn't known.
    /// </summary>
    /// <exception cref="ArgumentException">The text can't be read as that type.</exception>
    internal object? ReadInputText(string text, params IReadOnlyList<string> member)
    {
        return InputType(member) is { } type && !type.IsAssignableFrom(typeof(string)) ? PipelineCompiler.FromText(text, type) : text;
    }

    /// <summary>
    /// Reads JSON as the type that the steps need for this member of the input. It stays JSON if the steps need
    /// different types, or if the type isn't known; each step then reads it as its own.
    /// </summary>
    /// <exception cref="ArgumentException">The JSON can't be read as that type.</exception>
    internal object? ReadInputJson(JsonElement json, params IReadOnlyList<string> member) =>
        InputType(member) is { } type ? PipelineCompiler.FromJson(json, type) : json;

    /// <summary>The one type that the steps need for this member of the input, or null if there isn't exactly one.</summary>
    private Type? InputType(IReadOnlyList<string> member)
    {
        var types = _inputUses
            .Where(use => use.Members is { } members && members.SequenceEqual(member, StringComparer.OrdinalIgnoreCase))
            .Select(use => use.Type)
            .Distinct()
            .ToList();
        return types is [var type] ? type : null;
    }

    /// <summary>Checks that an input fits the steps that use it.</summary>
    /// <param name="input">The input.</param>
    /// <param name="only">Which members to check. Everything if not set.</param>
    /// <exception cref="ArgumentException">It doesn't fit.</exception>
    internal void CheckInput(object? input, Func<IReadOnlyList<string>, bool>? only = null)
    {
        if (_inputUses.Count == 0 && input is not null && only is null)
        {
            throw new ArgumentException($"Pipeline '{Name}' doesn't use its input, but was given one.", nameof(input));
        }

        foreach (var (path, type, members) in _inputUses)
        {
            if (only is not null && (members is null || !only(members)))
            {
                continue;
            }

            if (members is null)
            {
                if (!Fits(type, input))
                {
                    throw new ArgumentException(
                        $"Pipeline '{Name}' passes its input to {path}, which takes {type}, not {input?.GetType().ToString() ?? "null"}.",
                        nameof(input));
                }

                continue;
            }

            var shown = MemberPath.Show(StepInput.PipelineInputName, members);
            object? value;
            try
            {
                value = MemberPath.ValueOf(input, members, StepInput.PipelineInputName);
            }
            catch (ArgumentException exception)
            {
                throw new ArgumentException($"Pipeline '{Name}' uses {shown} in {path}, but {exception.Message}", nameof(input), exception);
            }

            if (!Fits(type, value))
            {
                throw new ArgumentException(
                    $"Pipeline '{Name}' passes {shown} to {path}, which takes {type}, not {value?.GetType().ToString() ?? "null"}.",
                    nameof(input));
            }
        }

        bool Fits(Type type, object? value)
        {
            try
            {
                return TaskDescriptor.Accepts(type, PipelineCompiler.FromJson(value, type));
            }
            catch (ArgumentException exception)
            {
                throw new ArgumentException($"The input of pipeline '{Name}' doesn't fit. {exception.Message}", nameof(input), exception);
            }
        }
    }
}

/// <summary>Where a pipeline uses its input, and which member of it.</summary>
internal sealed record InputUse(string Path, Type Type, IReadOnlyList<string>? Members);

/// <summary>One checked step. Nodes refer to each other by index.</summary>
// GetItems is set only for a step with forEach, and Parallel only matters there.
internal sealed record PipelineNode(
    string Id,
    TaskDescriptor Task,
    Func<PipelineValues, object?> GetInput,
    IReadOnlyList<PipelineCondition> Conditions,
    int DependencyCount,
    IReadOnlyList<int> Dependents,
    Func<PipelineValues, IReadOnlyList<object?>>? GetItems = null,
    int Parallel = 1);

/// <summary>A value that must be as required for a step to run.</summary>
internal sealed record PipelineCondition(string Name, Func<PipelineValues, object?> GetValue, bool Required);

/// <summary>The values that flow through one run of a pipeline.</summary>
internal sealed class PipelineValues
{
    public PipelineValues(object? input, int steps)
        : this(input, new object?[steps], null, 0, 0)
    {
    }

    private PipelineValues(object? input, object?[] outputs, object? item, int itemIndex, int itemCount)
    {
        Input = input;
        Outputs = outputs;
        Item = item;
        ItemIndex = itemIndex;
        ItemCount = itemCount;
    }

    public object? Input { get; }

    public object?[] Outputs { get; }

    /// <summary>In a step with <c>forEach</c>, the item being run.</summary>
    public object? Item { get; }

    /// <summary>The item's place in its list, counting from 0.</summary>
    public int ItemIndex { get; }

    /// <summary>How many items the list has.</summary>
    public int ItemCount { get; }

    /// <summary>The same values, as seen by one item of a step with <c>forEach</c>.</summary>
    public PipelineValues ForItem(object? item, int index, int count) => new(Input, Outputs, item, index, count);
}
