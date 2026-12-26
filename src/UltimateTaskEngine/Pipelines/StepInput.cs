namespace UltimateTaskEngine;

/// <summary>Says where a step's input comes from.</summary>
public abstract record StepInput
{
    private protected StepInput()
    {
    }

    /// <summary>The input given to the whole pipeline.</summary>
    public static StepInput Pipeline { get; } = new PipelineInput(null);

    /// <summary>In a step with <c>forEach</c>, the item that one run of its task is for.</summary>
    public static StepInput Item { get; } = new ItemInput(null);

    internal const string PipelineInputName = "$input";

    internal const string ItemName = "$item";

    internal const string MatchingName = "$matching";

    /// <summary>
    /// The output of another step, which runs first, or a member of it: <c>orders</c>, <c>orders.Rows</c>.
    /// <c>$input</c> means the pipeline's input, and <c>$input.LastSuccessAt</c> a member of it. In a step with
    /// <c>forEach</c>, <c>$item</c> means the item, and <c>$item.Region</c> a member of it; <c>$matching.pdf</c>
    /// means what step <c>pdf</c> made for the same item, and <c>$matching.pdf.Name</c> a member of that. Step
    /// <c>pdf</c> must then have a <c>forEach</c> over the same list.
    /// </summary>
    /// <remarks>
    /// A member is a property, or a key of a dictionary, and capital and small letters don't matter. A member of
    /// null is null. Members of a step's output are checked when the pipeline is created, and members of the
    /// pipeline's input when it's run.
    /// </remarks>
    /// <param name="source">
    /// The other step's id, <c>$input</c>, <c>$item</c> or <c>$matching.</c> and a step's id, optionally followed by
    /// members after dots.
    /// </param>
    /// <returns>The input.</returns>
    public static StepInput From(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var dot = source.IndexOf('.', StringComparison.Ordinal);
        var (name, members) = dot < 0 ? (source, null) : (source[..dot], source[(dot + 1)..].Split('.'));
        if (name.Equals(PipelineInputName, StringComparison.OrdinalIgnoreCase))
        {
            return new PipelineInput(members);
        }

        if (name.Equals(MatchingName, StringComparison.OrdinalIgnoreCase))
        {
            return new MatchingOutput(members?[0], members is { Length: > 1 } ? members[1..] : null);
        }

        return name.Equals(ItemName, StringComparison.OrdinalIgnoreCase) ? new ItemInput(members) : new StepOutput(name, members);
    }

    /// <summary>A fixed value. Don't change it afterwards: every run of the pipeline shares it.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The input.</returns>
    public static StepInput Value(object? value) => new FixedValue(value);

    /// <summary>
    /// A new object whose constructor parameters are filled in by name, each from its own source.
    /// Use it for steps that need several inputs or settings. A record works well as the input type.
    /// </summary>
    /// <param name="fields">Constructor parameter names and their sources. Case is ignored.</param>
    /// <returns>The input.</returns>
    public static StepInput Fields(params (string Name, StepInput Source)[] fields) =>
        new FieldSet([.. fields.Select(f => KeyValuePair.Create(f.Name, f.Source))]);

    /// <summary>
    /// A new list whose items each have a source of their own, such as filter conditions of which one takes its
    /// value from the pipeline's input. For a list that's always the same, <see cref="Value"/> is enough.
    /// </summary>
    /// <param name="items">The items' sources, in order.</param>
    /// <returns>The input.</returns>
    public static StepInput List(params StepInput[] items) => new ItemList([.. items]);

    internal sealed record PipelineInput(IReadOnlyList<string>? Members) : StepInput;

    internal sealed record ItemInput(IReadOnlyList<string>? Members) : StepInput;

    /// <summary>What another step with forEach made for the same item. No step id is a mistake that's reported later.</summary>
    internal sealed record MatchingOutput(string? StepId, IReadOnlyList<string>? Members) : StepInput;

    internal sealed record StepOutput(string StepId, IReadOnlyList<string>? Members = null) : StepInput;

    internal sealed record FixedValue(object? Content) : StepInput;

    internal sealed record FieldSet(IReadOnlyList<KeyValuePair<string, StepInput>> Sources) : StepInput;

    internal sealed record ItemList(IReadOnlyList<StepInput> Sources) : StepInput;
}
