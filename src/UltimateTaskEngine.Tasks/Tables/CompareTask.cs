namespace UltimateTaskEngine.Tasks;

/// <summary>Input for <see cref="CompareTask"/>.</summary>
/// <param name="Before">The old version.</param>
/// <param name="After">The new version. It must have the same columns, in any order.</param>
/// <param name="Keys">The columns that say which rows belong together. Every row needs its own key.</param>
/// <param name="Ignore">Columns that aren't compared, such as a time of the last change. They're still in the result.</param>
/// <param name="ChangesColumn">The name of a new column that lists the changed columns, such as <c>Price, Status</c>. Leave out for none.</param>
public sealed record CompareInput(
    Table Before, Table After, IReadOnlyList<string> Keys, IReadOnlyList<string>? Ignore = null, string? ChangesColumn = null);

/// <summary>Finds the rows that were added, removed or changed between two versions of a table.</summary>
/// <remarks>
/// The result has a <c>Change</c> column (<c>Added</c>, <c>Removed</c> or <c>Changed</c>), the keys, and each other
/// column twice: <c>Price</c> has the new value and <c>Old_Price</c> the old one. Rows that stayed the same are left
/// out. Added and changed rows come first, in the order of the new table, then removed rows.
/// </remarks>
[TaskType("table.compare")]
public sealed class CompareTask : ITask<CompareInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(CompareInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var (before, after) = (input.Before, input.After);
        if (input.Keys.Count == 0)
        {
            throw new ArgumentException("A comparison needs at least one key column.");
        }

        CheckColumns(before, after, "old", "new");
        var afterKeys = input.Keys.Select(after.IndexOf).ToArray();
        var beforeKeys = input.Keys.Select(before.IndexOf).ToArray();
        var afterOthers = Enumerable.Range(0, after.Columns.Count).Except(afterKeys).ToArray();
        var beforeOthers = afterOthers.Select(i => before.IndexOf(after.Columns[i].Name)).ToArray();

        var ignored = (input.Ignore ?? []).Select(after.IndexOf).ToHashSet();
        if (ignored.Overlaps(afterKeys))
        {
            throw new ArgumentException("A key column can't be ignored.");
        }

        var old = ByKey(before, beforeKeys, "old", cancellationToken);
        var current = ByKey(after, afterKeys, "new", cancellationToken);
        var rows = new List<IReadOnlyList<object?>>();
        foreach (var (key, row) in current)
        {
            var isKnown = old.TryGetValue(key, out var oldRow);
            object?[] newValues = [.. afterOthers.Select(i => row[i])];
            object?[] oldValues = [.. beforeOthers.Select(i => isKnown ? oldRow![i] : null)];
            var changes = Enumerable.Range(0, afterOthers.Length)
                .Where(i => isKnown && !ignored.Contains(afterOthers[i]) && !Equals(newValues[i], oldValues[i]))
                .Select(i => after.Columns[afterOthers[i]].Name)
                .ToArray();
            if (!isKnown || changes.Length > 0)
            {
                Add(isKnown ? "Changed" : "Added", isKnown ? string.Join(", ", changes) : null, key, newValues, oldValues);
            }
        }

        foreach (var (key, row) in old.Where(r => !current.ContainsKey(r.Key)))
        {
            Add("Removed", null, key, new object?[afterOthers.Length], [.. beforeOthers.Select(i => row[i])]);
        }

        return Task.FromResult(Table.FromChecked(
            [
                new Column("Change"),
                .. input.ChangesColumn is { } name ? [new Column(name)] : Array.Empty<Column>(),
                .. afterKeys.Select(i => after.Columns[i]),
                .. afterOthers.SelectMany(i => new[] { after.Columns[i], after.Columns[i] with { Name = $"Old_{after.Columns[i].Name}" } }),
            ],
            rows));

        void Add(string change, string? changes, object?[] key, object?[] newValues, object?[] oldValues) => rows.Add(
        [
            change,
            .. input.ChangesColumn is null ? [] : new object?[] { changes },
            .. key,
            .. newValues.Zip(oldValues).SelectMany(pair => new[] { pair.First, pair.Second }),
        ]);
    }

    /// <summary>Checks that two tables have the same columns, in any order.</summary>
    internal static void CheckColumns(Table before, Table after, string beforeName, string afterName)
    {
        foreach (var name in before.Columns.Concat(after.Columns).Select(c => c.Name))
        {
            if (before.TryIndexOf(name) is not { } i || after.TryIndexOf(name) is not { } j)
            {
                throw new ArgumentException(
                    $"Only the {(before.TryIndexOf(name) is null ? afterName : beforeName)} table has a column '{name}'. Use table.select to make them the same.");
            }

            if (before.Columns[i].Type != after.Columns[j].Type)
            {
                throw new ArgumentException(
                    $"Column '{name}' is {before.Columns[i].Type} in the {beforeName} table and {after.Columns[j].Type} in the {afterName} one. "
                    + "Convert one of them with table.select first.");
            }
        }
    }

    private static OrderedDictionary<object?[], IReadOnlyList<object?>> ByKey(
        Table table, int[] keys, string which, CancellationToken cancellationToken)
    {
        var rows = new OrderedDictionary<object?[], IReadOnlyList<object?>>(new CellsComparer(ignoreCase: false));
        for (var i = 0; i < table.Rows.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            object?[] key = [.. keys.Select(k => table.Rows[i][k])];
            if (Array.Exists(key, k => k is null))
            {
                throw new InvalidDataException($"In the {which} table, row {i + 1} has no key.");
            }

            if (!rows.TryAdd(key, table.Rows[i]))
            {
                throw new InvalidDataException(
                    $"In the {which} table, row {i + 1} has the same key as an earlier row: {string.Join(", ", key.Select(Cell.Shorten))}.");
            }
        }

        return rows;
    }
}
