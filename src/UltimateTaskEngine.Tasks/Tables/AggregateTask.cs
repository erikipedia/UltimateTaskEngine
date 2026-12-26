namespace UltimateTaskEngine.Tasks;

/// <summary>A column of the result.</summary>
/// <param name="Function">How values are combined.</param>
/// <param name="Column">The column to combine. Can be left out to count rows.</param>
/// <param name="Name">The result's name. Leave out for a name such as <c>Sum_Price</c>.</param>
/// <param name="Separator">What to put between values that are concatenated.</param>
/// <param name="Columns">For <see cref="AggregateFunction.JsonArray"/>, several columns instead of one, which gives one object per row.</param>
/// <param name="Where">Conditions on the rows that count, for example to add up only what's paid. The group stays, even if no row counts.</param>
/// <param name="Match">Whether all of those conditions must hold or one is enough.</param>
public sealed record Aggregation(
    AggregateFunction Function,
    string? Column = null,
    string? Name = null,
    string Separator = ", ",
    IReadOnlyList<string>? Columns = null,
    IReadOnlyList<FilterCondition>? Where = null,
    FilterMatch Match = FilterMatch.All);

/// <summary>Input for <see cref="AggregateTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="GroupBy">The columns whose values make a group. If empty, the whole table is one group.</param>
/// <param name="Aggregations">What to work out for each group.</param>
/// <param name="IgnoreCase">Whether capital and small letters count as the same.</param>
public sealed record AggregateInput(
    Table Table, IReadOnlyList<string> GroupBy, IReadOnlyList<Aggregation> Aggregations, bool IgnoreCase = false);

/// <summary>Groups rows and works out counts, sums and the like for each group.</summary>
/// <remarks>Groups are in the order in which they first appear. Rows with null in a group column form a group too.</remarks>
[TaskType("table.aggregate")]
public sealed class AggregateTask : ITask<AggregateInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(AggregateInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Table;
        if (input.GroupBy.Count + input.Aggregations.Count == 0)
        {
            throw new ArgumentException("An aggregate needs columns to group by, something to work out, or both.");
        }

        var groupBy = input.GroupBy.Select(table.IndexOf).ToArray();
        var aggregators = input.Aggregations
            .Select(a => new Aggregator(
                table,
                a.Function,
                a.Column,
                a.Separator,
                input.IgnoreCase,
                a.Columns,
                a.Where is null ? null : RowConditions.CreateTest(a.Where, a.Match, table)))
            .ToArray();
        var names = input.Aggregations.Select(a =>
            a.Name ?? Aggregator.NameOf(a.Function) + (a.Column is null ? "" : $"_{a.Column}"));
        Column[] columns =
        [
            .. groupBy.Select(i => table.Columns[i]),
            .. names.Zip(aggregators, (name, aggregator) => new Column(name, aggregator.OutputType)),
        ];

        var groups = Groups.Of(table, groupBy, input.IgnoreCase, cancellationToken);
        if (groupBy.Length == 0 && groups.Count == 0)
        {
            // As in SQL: the total of an empty table is still one row.
            groups = [([], [])];
        }

        var rows = new List<IReadOnlyList<object?>>(groups.Count);
        foreach (var (key, members) in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            rows.Add([.. key, .. aggregators.Select(a => a.Compute(members))]);
        }

        return Task.FromResult(Table.FromChecked(columns, rows));
    }
}

/// <summary>Puts rows with the same values together.</summary>
internal static class Groups
{
    /// <returns>The groups, in the order in which they first appear.</returns>
    public static List<(object?[] Key, List<IReadOnlyList<object?>> Rows)> Of(
        Table table, int[] columns, bool ignoreCase, CancellationToken cancellationToken)
    {
        var groups = new List<(object?[], List<IReadOnlyList<object?>>)>();
        var byKey = new Dictionary<object?[], List<IReadOnlyList<object?>>>(new CellsComparer(ignoreCase));
        foreach (var row in table.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            object?[] key = [.. columns.Select(c => row[c])];
            if (!byKey.TryGetValue(key, out var members))
            {
                byKey.Add(key, members = []);
                groups.Add((key, members));
            }

            members.Add(row);
        }

        return groups;
    }
}
