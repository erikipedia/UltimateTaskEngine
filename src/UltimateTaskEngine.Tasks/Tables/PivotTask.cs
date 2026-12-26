namespace UltimateTaskEngine.Tasks;

/// <summary>Input for <see cref="PivotTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="Rows">The columns whose values make a row of the result.</param>
/// <param name="Column">The column whose values become the new columns.</param>
/// <param name="Value">The column whose values fill the new columns. Can be left out to count rows.</param>
/// <param name="Function">How to combine several values for the same place.</param>
/// <param name="TotalColumn">Whether to add a last column named <c>Total</c>, over all new columns.</param>
/// <param name="TotalRow">
/// Whether to add a last row over all rows. It says <c>Total</c> in the first row column if that holds text, and has null
/// in the others.
/// </param>
public sealed record PivotInput(
    Table Table,
    IReadOnlyList<string> Rows,
    string Column,
    string? Value = null,
    AggregateFunction Function = AggregateFunction.Sum,
    bool TotalColumn = false,
    bool TotalRow = false);

/// <summary>Turns the values of one column into columns, for example one per month.</summary>
/// <remarks>
/// The new columns are in sorted order. Rows with null in that column go into a column named <c>(none)</c>. Totals are
/// worked out from the original values, so the total of averages is the average of everything.
/// </remarks>
[TaskType("table.pivot")]
public sealed class PivotTask : ITask<PivotInput, Table>
{
    private const int MaxNewColumns = 1000;

    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(PivotInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Table;
        var rowColumns = input.Rows.Select(table.IndexOf).ToArray();
        var pivot = table.IndexOf(input.Column);
        var aggregator = new Aggregator(table, input.Function, input.Value, ", ", ignoreCase: false);
        var headers = table.Rows.Select(r => r[pivot]).Distinct()
            .Order(Comparer<object?>.Create((a, b) => Cell.Compare(a, b, ignoreCase: false))).ToArray();
        if (headers.Length > MaxNewColumns)
        {
            throw new InvalidDataException(
                $"Column '{input.Column}' has {headers.Length} different values, and a pivot can make at most {MaxNewColumns} columns.");
        }

        var rows = new List<IReadOnlyList<object?>>();
        foreach (var (key, members) in Groups.Of(table, rowColumns, ignoreCase: false, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            rows.Add([.. key, .. Values(members)]);
        }

        if (input.TotalRow)
        {
            var labels = new object?[rowColumns.Length];
            if (rowColumns.Length > 0 && table.Columns[rowColumns[0]].Type == ColumnType.Text)
            {
                labels[0] = "Total";
            }

            rows.Add([.. labels, .. Values(table.Rows)]);
        }

        return Task.FromResult(Table.FromChecked(
            [
                .. rowColumns.Select(i => table.Columns[i]),
                .. headers.Select(h => new Column(h is null ? "(none)" : Cell.ToText(h), aggregator.OutputType)),
                .. input.TotalColumn ? [new Column("Total", aggregator.OutputType)] : Array.Empty<Column>(),
            ],
            rows));

        IEnumerable<object?> Values(IReadOnlyList<IReadOnlyList<object?>> members)
        {
            var byHeader = members.ToLookup(r => r[pivot]);
            var values = headers.Select(h => aggregator.Compute([.. byHeader[h]]));
            return input.TotalColumn ? values.Append(aggregator.Compute(members)) : values;
        }
    }
}
