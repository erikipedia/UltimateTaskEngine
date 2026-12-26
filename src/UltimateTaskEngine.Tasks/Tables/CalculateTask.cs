namespace UltimateTaskEngine.Tasks;

/// <summary>Input for <see cref="CalculateTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="Name">The new column's name.</param>
/// <param name="Formula">The formula, such as <c>IF(qty > 10, price * 0.9, price)</c>.</param>
/// <param name="Values">Other values that the formula can use by name, such as some from the pipeline's input.</param>
/// <param name="Replace">Whether to replace a column that already has the name. Otherwise that's an error.</param>
public sealed record CalculateInput(
    Table Table, string Name, string Formula, IReadOnlyDictionary<string, object?>? Values = null, bool Replace = false);

/// <summary>
/// Adds a column that an Excel-style formula works out from the row's other columns. Mistakes in the formula are found
/// before the first row. Arithmetic and comparisons with a null give null, as in SQL.
/// </summary>
[TaskType("table.calculate")]
public sealed class CalculateTask : ITask<CalculateInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(CalculateInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Table;
        var formula = new Formula(input.Formula, table, input.Values, context.RunStartedAt);
        var type = formula.Type ?? throw new ArgumentException($"The formula '{Cell.Shorten(input.Formula)}' is always null.");
        var replaced = table.TryIndexOf(input.Name);
        if (replaced is not null && !input.Replace)
        {
            throw new ArgumentException($"There already is a column '{input.Name}'. Set replace to replace it.");
        }

        var rows = new List<IReadOnlyList<object?>>(table.Rows.Count);
        foreach (var row in table.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = formula.Compute(row, rows.Count);
            object?[] copy = replaced is null ? [.. row, value] : [.. row];
            copy[replaced ?? ^1] = value;
            rows.Add(copy);
        }

        var column = new Column(input.Name, type);
        return Task.FromResult(Table.FromChecked(
            replaced is null ? [.. table.Columns, column] : table.Columns.Select((c, i) => i == replaced ? column : c), rows));
    }
}
