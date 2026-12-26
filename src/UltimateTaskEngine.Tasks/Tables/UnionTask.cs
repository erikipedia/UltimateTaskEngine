namespace UltimateTaskEngine.Tasks;

/// <summary>Input for <see cref="UnionTask"/>.</summary>
/// <param name="First">The table whose rows come first.</param>
/// <param name="Second">The other table.</param>
/// <param name="Missing">What to do if not every table has a column.</param>
/// <param name="Tables">
/// Any number of tables, instead of <paramref name="First"/> and <paramref name="Second"/>. For example the output of a
/// step with <c>forEach</c> that reads one file at a time. There must be at least one.
/// </param>
public sealed record UnionInput(
    Table? First = null, Table? Second = null, MissingColumn Missing = MissingColumn.Fail, IReadOnlyList<Table>? Tables = null);

/// <summary>Puts the rows of tables together, matching columns by name. Rows that are the same are kept.</summary>
[TaskType("table.union")]
public sealed class UnionTask : ITask<UnionInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(UnionInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var tables = input switch
        {
            { First: { } first, Second: { } second, Tables: null } => [first, second],
            { First: null, Second: null, Tables: { Count: > 0 } list } => list,
            { First: null, Second: null, Tables: not null } => throw new ArgumentException("The list of tables is empty, so there are no columns."),
            _ => throw new ArgumentException("Give either first and second, or a list of tables."),
        };
        Column[] columns = [.. tables.SelectMany(t => t.Columns).DistinctBy(c => c.Name, StringComparer.OrdinalIgnoreCase)];
        foreach (var column in columns)
        {
            var having = tables.TakeWhile(t => t.TryIndexOf(column.Name) is null).Count();
            for (var i = 0; i < tables.Count; i++)
            {
                if (tables[i].TryIndexOf(column.Name) is not { } index)
                {
                    if (input.Missing == MissingColumn.Fail)
                    {
                        throw new ArgumentException($"Table {having + 1} has a column '{column.Name}', but table {i + 1} doesn't.");
                    }
                }
                else if (tables[i].Columns[index].Type is var type && type != column.Type)
                {
                    throw new ArgumentException(
                        $"Column '{column.Name}' is {column.Type} in table {having + 1} and {type} in table {i + 1}. "
                        + "Convert one of them with table.select first.");
                }
            }
        }

        var rows = new List<IReadOnlyList<object?>>(tables.Sum(t => t.Rows.Count));
        foreach (var table in tables)
        {
            var sources = columns.Select(c => table.TryIndexOf(c.Name)).ToArray();
            foreach (var row in table.Rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                rows.Add([.. sources.Select(s => s is { } index ? row[index] : null)]);
            }
        }

        return Task.FromResult(Table.FromChecked(columns, rows));
    }
}
