namespace UltimateTaskEngine.Tasks;

/// <summary>How a filter compares a column with a value.</summary>
public enum FilterOperator
{
    /// <summary>The same value.</summary>
    Equals,

    /// <summary>Another value. Null is neither equal nor unequal to anything, so it doesn't count.</summary>
    NotEquals,

    /// <summary>Smaller, earlier or, for text, earlier in character order.</summary>
    LessThan,

    /// <summary>Smaller or the same.</summary>
    LessThanOrEqual,

    /// <summary>Larger.</summary>
    GreaterThan,

    /// <summary>Larger or the same.</summary>
    GreaterThanOrEqual,

    /// <summary>The text contains the value.</summary>
    Contains,

    /// <summary>The text starts with the value.</summary>
    StartsWith,

    /// <summary>The text ends with the value.</summary>
    EndsWith,

    /// <summary>There is no value.</summary>
    IsNull,

    /// <summary>There is a value.</summary>
    IsNotNull,

    /// <summary>One of the values in a list.</summary>
    In,

    /// <summary>None of the values in a list. Null doesn't count, as with <see cref="NotEquals"/>.</summary>
    NotIn,

    /// <summary>The text doesn't contain the value. Null doesn't count.</summary>
    NotContains,

    /// <summary>The text doesn't start with the value. Null doesn't count.</summary>
    NotStartsWith,

    /// <summary>The text doesn't end with the value. Null doesn't count.</summary>
    NotEndsWith,
}

/// <summary>Whether all conditions must hold or one is enough.</summary>
public enum FilterMatch
{
    /// <summary>Every condition must hold.</summary>
    All,

    /// <summary>At least one condition must hold.</summary>
    Any,
}

/// <summary>A test of one column.</summary>
/// <param name="Column">The column's name.</param>
/// <param name="Operator">The comparison.</param>
/// <param name="Value">What to compare with. It's converted to the column's type. Leave out for the null tests.</param>
/// <param name="IgnoreCase">Whether capital and small letters count as the same.</param>
/// <param name="Values">The list for <see cref="FilterOperator.In"/> and <see cref="FilterOperator.NotIn"/>. It may be empty, but can't hold null.</param>
/// <param name="OtherColumn">Another column of the same row to compare with, instead of a value. If either is null, the condition doesn't hold.</param>
public sealed record FilterCondition(
    string Column,
    FilterOperator Operator,
    object? Value = null,
    bool IgnoreCase = false,
    IReadOnlyList<object?>? Values = null,
    string? OtherColumn = null);

/// <summary>Input for <see cref="FilterTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="Conditions">The tests, at least one. Give these or <paramref name="Formula"/>.</param>
/// <param name="Match">Whether all conditions must hold or one is enough.</param>
/// <param name="Formula">
/// A formula that's true for the rows to keep, such as <c>paid and (total > 100 or region = 'North')</c>. The same
/// formulas as in <see cref="CalculateTask"/>.
/// </param>
/// <param name="Values">Other values that the formula can use by name, such as some from the pipeline's input.</param>
public sealed record FilterInput(
    Table Table,
    IReadOnlyList<FilterCondition>? Conditions = null,
    FilterMatch Match = FilterMatch.All,
    string? Formula = null,
    IReadOnlyDictionary<string, object?>? Values = null);

/// <summary>Keeps the rows that meet conditions or a formula. As in SQL, a comparison with null never holds.</summary>
[TaskType("table.filter")]
public sealed class FilterTask : ITask<FilterInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(FilterInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Table;
        var test = RowConditions.CreateTest(table, input.Conditions, input.Match, input.Formula, input.Values, context)
            ?? throw new ArgumentException("At least one condition is needed, or a formula.");
        var rows = new List<IReadOnlyList<object?>>();
        var index = 0;
        foreach (var row in table.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (test(row, index++))
            {
                rows.Add(row);
            }
        }

        return Task.FromResult(Table.FromChecked(table.Columns, rows));
    }
}
