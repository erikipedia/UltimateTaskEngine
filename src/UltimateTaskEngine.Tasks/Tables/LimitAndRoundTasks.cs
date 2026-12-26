namespace UltimateTaskEngine.Tasks;

/// <summary>Input for <see cref="LimitTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="Count">How many rows to keep at most.</param>
/// <param name="Skip">How many rows to leave out first.</param>
public sealed record LimitInput(Table Table, int Count, int Skip = 0);

/// <summary>Keeps the first rows. Sort first if it matters which ones those are.</summary>
[TaskType("table.limit")]
public sealed class LimitTask : ITask<LimitInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(LimitInput input, TaskContext context, CancellationToken cancellationToken) =>
        input.Count < 0 || input.Skip < 0
            ? throw new ArgumentException("The number of rows to keep or skip can't be negative.")
            : Task.FromResult(Table.FromChecked(input.Table.Columns, [.. input.Table.Rows.Skip(input.Skip).Take(input.Count)]));
}

/// <summary>Which way a number is rounded.</summary>
public enum RoundDirection
{
    /// <summary>To the nearest. Halves go away from zero, as in SQL: 2.5 becomes 3 and -2.5 becomes -3.</summary>
    Nearest,

    /// <summary>Down: 2.7 becomes 2 and -2.1 becomes -3.</summary>
    Floor,

    /// <summary>Up: 2.1 becomes 3 and -2.7 becomes -2.</summary>
    Ceiling,

    /// <summary>Toward zero, which cuts digits off: 2.7 becomes 2 and -2.7 becomes -2. Excel calls this ROUNDDOWN.</summary>
    TowardZero,
}

/// <summary>Input for <see cref="RoundTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="Columns">The number columns to round. Leave out for all Decimal and Double columns.</param>
/// <param name="Decimals">How many digits to keep after the decimal point.</param>
/// <param name="Direction">Which way to round.</param>
public sealed record RoundInput(
    Table Table, IReadOnlyList<string>? Columns = null, int Decimals = 0, RoundDirection Direction = RoundDirection.Nearest);

/// <summary>Rounds numbers.</summary>
[TaskType("table.round")]
public sealed class RoundTask : ITask<RoundInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(RoundInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Table;
        Rounding.Check(input.Decimals, input.Direction);
        var names = input.Columns ?? [.. table.Columns.Where(c => c.Type is ColumnType.Decimal or ColumnType.Double).Select(c => c.Name)];
        var indexes = names.Select(table.IndexOf).ToHashSet();
        foreach (var column in indexes.Select(i => table.Columns[i]))
        {
            if (column.Type is not (ColumnType.Integer or ColumnType.Decimal or ColumnType.Double))
            {
                throw new ArgumentException($"Only numbers can be rounded, but column '{column.Name}' holds {column.Type}.");
            }
        }

        var rows = new List<IReadOnlyList<object?>>(table.Rows.Count);
        foreach (var row in table.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            rows.Add([.. row.Select((cell, i) => indexes.Contains(i) && cell is not null ? Rounding.Round(cell, input.Decimals, input.Direction) : cell)]);
        }

        return Task.FromResult(Table.FromChecked(table.Columns, rows));
    }
}
