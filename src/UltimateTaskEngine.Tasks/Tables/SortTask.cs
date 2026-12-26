namespace UltimateTaskEngine.Tasks;

/// <summary>A column to sort by.</summary>
/// <param name="Column">The column's name.</param>
/// <param name="Descending">Whether the largest comes first.</param>
/// <param name="IgnoreCase">Whether capital and small letters count as the same.</param>
public sealed record SortKey(string Column, bool Descending = false, bool IgnoreCase = false);

/// <summary>Input for <see cref="SortTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="Keys">What to sort by, the most important first.</param>
public sealed record SortInput(Table Table, IReadOnlyList<SortKey> Keys);

/// <summary>
/// Sorts rows. Nulls come first, or last when descending. Text is sorted by character code, not by the
/// rules of a language. Rows with equal keys keep their order.
/// </summary>
[TaskType("table.sort")]
public sealed class SortTask : ITask<SortInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(SortInput input, TaskContext context, CancellationToken cancellationToken)
    {
        if (input.Keys.Count == 0)
        {
            throw new ArgumentException("Sorting needs at least one column.");
        }

        var keys = input.Keys.Select(k => (Index: input.Table.IndexOf(k.Column), k.Descending, k.IgnoreCase)).ToArray();
        var rows = input.Table.Rows.Order(Comparer<IReadOnlyList<object?>>.Create((left, right) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var (index, descending, ignoreCase) in keys)
            {
                var order = Cell.Compare(left[index], right[index], ignoreCase);
                if (order != 0)
                {
                    return descending ? -Math.Sign(order) : order;
                }
            }

            return 0;
        }));
        try
        {
            return Task.FromResult(Table.FromChecked(input.Table.Columns, [.. rows]));
        }
        catch (InvalidOperationException exception) when (exception.InnerException is OperationCanceledException)
        {
            // Sorting wraps whatever the comparison throws.
            throw new OperationCanceledException(cancellationToken);
        }
    }
}
