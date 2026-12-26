namespace UltimateTaskEngine.Tasks;

/// <summary>One group of rows from <see cref="SplitTask"/>.</summary>
/// <param name="Key">The values the group's rows share, by column name. Case is ignored in names.</param>
/// <param name="Rows">The group's rows, with all the table's columns, in their order in the table.</param>
public sealed record TableGroup(IReadOnlyDictionary<string, object?> Key, Table Rows);

/// <summary>Input for <see cref="SplitTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="GroupBy">The columns whose values make a group.</param>
/// <param name="IgnoreCase">Whether capital and small letters count as the same.</param>
public sealed record SplitInput(Table Table, IReadOnlyList<string> GroupBy, bool IgnoreCase = false);

/// <summary>
/// Splits a table into groups of rows that share values, such as one per region, for a step with
/// <c>forEach</c>: there <c>$item.rows</c> is a group's rows and <c>$item.key.region</c> its region.
/// </summary>
/// <remarks>Groups are in the order in which they first appear. Rows with null in a group column form a group too.</remarks>
[TaskType("table.split")]
public sealed class SplitTask : ITask<SplitInput, IReadOnlyList<TableGroup>>
{
    /// <inheritdoc/>
    public Task<IReadOnlyList<TableGroup>> ExecuteAsync(SplitInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Table;
        if (input.GroupBy.Count == 0)
        {
            throw new ArgumentException("Name at least one column to group by.");
        }

        var columns = input.GroupBy.Select(table.IndexOf).Distinct().ToArray();
        IReadOnlyList<TableGroup> groups =
        [
            .. Groups.Of(table, columns, input.IgnoreCase, cancellationToken).Select(group => new TableGroup(
                Rows.Of(columns.Select(c => table.Columns[c].Name), group.Key),
                Table.FromChecked(table.Columns, group.Rows))),
        ];
        return Task.FromResult(groups);
    }
}

/// <summary>Input for <see cref="RowsTask"/>.</summary>
/// <param name="Table">The table.</param>
public sealed record RowsInput(Table Table);

/// <summary>
/// Turns a table into its rows, each a set of values by column name, for a step with <c>forEach</c>: there
/// <c>$item.email</c> is a row's email, and <c>$item</c> can fill a template's values.
/// </summary>
/// <remarks>Case is ignored in column names.</remarks>
[TaskType("table.rows")]
public sealed class RowsTask : ITask<RowsInput, IReadOnlyList<IReadOnlyDictionary<string, object?>>>
{
    /// <inheritdoc/>
    public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ExecuteAsync(
        RowsInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var names = input.Table.Columns.Select(c => c.Name).ToArray();
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows = [.. input.Table.Rows.Select(row => Rows.Of(names, row))];
        return Task.FromResult(rows);
    }
}

internal static class Rows
{
    /// <summary>Values by name, ignoring case.</summary>
    public static IReadOnlyDictionary<string, object?> Of(IEnumerable<string> names, IReadOnlyList<object?> values)
    {
        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, i) in names.Select((n, i) => (n, i)))
        {
            row.Add(name, values[i]);
        }

        return row.AsReadOnly();
    }
}
