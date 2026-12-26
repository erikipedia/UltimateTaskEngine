namespace UltimateTaskEngine.Tasks;

/// <summary>Input for <see cref="DistinctTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="Columns">The columns that say whether two rows are the same. Leave out for all.</param>
/// <param name="IgnoreCase">Whether capital and small letters count as the same.</param>
public sealed record DistinctInput(Table Table, IReadOnlyList<string>? Columns = null, bool IgnoreCase = false);

/// <summary>Removes duplicate rows. The first of each stays, with all its columns. Sort first if it matters which one that is.</summary>
[TaskType("table.distinct")]
public sealed class DistinctTask : ITask<DistinctInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(DistinctInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Table;
        if (input.Columns is { Count: 0 })
        {
            throw new ArgumentException("Name at least one column, or leave them out to compare whole rows.");
        }

        var columns = (input.Columns ?? [.. table.Columns.Select(c => c.Name)]).Select(table.IndexOf).ToArray();
        return Task.FromResult(Table.FromChecked(
            table.Columns, [.. Groups.Of(table, columns, input.IgnoreCase, cancellationToken).Select(g => g.Rows[0])]));
    }
}

/// <summary>Input for <see cref="DifferenceTask"/>.</summary>
/// <param name="First">The table whose rows are returned.</param>
/// <param name="Second">The table with the rows to leave out. It must have the same columns, in any order.</param>
/// <param name="IgnoreCase">Whether capital and small letters count as the same.</param>
public sealed record DifferenceInput(Table First, Table Second, bool IgnoreCase = false);

/// <summary>
/// Returns the rows of the first table that aren't in the second, comparing whole rows (SQL <c>EXCEPT</c>). Nulls count
/// as the same. Unlike in SQL, duplicates in the first table are kept; <c>table.distinct</c> removes them.
/// </summary>
/// <remarks>To compare only some columns, use <c>table.join</c> with <c>Exclude</c>.</remarks>
[TaskType("table.difference")]
public sealed class DifferenceTask : ITask<DifferenceInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(DifferenceInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var (first, second) = (input.First, input.Second);
        CompareTask.CheckColumns(first, second, "first", "second");
        var order = first.Columns.Select(c => second.IndexOf(c.Name)).ToArray();
        var known = second.Rows.Select(row => order.Select(i => row[i]).ToArray()).ToHashSet(new CellsComparer(input.IgnoreCase));
        var rows = new List<IReadOnlyList<object?>>();
        foreach (var row in first.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!known.Contains([.. row]))
            {
                rows.Add(row);
            }
        }

        return Task.FromResult(Table.FromChecked(first.Columns, rows));
    }
}

/// <summary>Input for <see cref="HasRowsTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="Conditions">Which rows count. Leave out to count all, or give a <paramref name="Formula"/>.</param>
/// <param name="Match">Whether all conditions must hold or one is enough.</param>
/// <param name="Formula">A formula that's true for the rows that count, as in <see cref="CalculateTask"/>.</param>
/// <param name="Values">Other values that the formula can use by name.</param>
/// <param name="AtLeast">How many rows are needed.</param>
/// <param name="AtMost">How many rows are allowed. Leave out for any number.</param>
public sealed record HasRowsInput(
    Table Table,
    IReadOnlyList<FilterCondition>? Conditions = null,
    FilterMatch Match = FilterMatch.All,
    string? Formula = null,
    IReadOnlyDictionary<string, object?>? Values = null,
    int AtLeast = 1,
    int? AtMost = null);

/// <summary>
/// Says whether a table has rows, or enough rows that meet conditions, for another step's <c>when</c> or <c>unless</c>.
/// </summary>
[TaskType("table.has-rows")]
public sealed class HasRowsTask : ITask<HasRowsInput, bool>
{
    /// <inheritdoc/>
    public Task<bool> ExecuteAsync(HasRowsInput input, TaskContext context, CancellationToken cancellationToken)
    {
        if (input.AtLeast < 0 || input.AtMost < input.AtLeast)
        {
            throw new ArgumentException($"There can't be at least {input.AtLeast} and at most {input.AtMost?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "any"} rows.");
        }

        var rows = input.Table.Rows;
        var count = rows.Count;
        if (RowConditions.CreateTest(input.Table, input.Conditions, input.Match, input.Formula, input.Values, context) is { } test)
        {
            count = 0;
            for (var i = 0; i < rows.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                count += test(rows[i], i) ? 1 : 0;
            }
        }

        return Task.FromResult(count >= input.AtLeast && !(count > input.AtMost));
    }
}
