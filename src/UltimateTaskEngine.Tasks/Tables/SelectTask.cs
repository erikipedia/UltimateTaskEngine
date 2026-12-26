namespace UltimateTaskEngine.Tasks;

/// <summary>What to do about a column that isn't there.</summary>
public enum MissingColumn
{
    /// <summary>Fail.</summary>
    Fail,

    /// <summary>Add it, with nulls.</summary>
    AddEmpty,
}

/// <summary>A column of the result.</summary>
/// <param name="From">The column's name in the table.</param>
/// <param name="To">Its new name. Leave out to keep the name.</param>
/// <param name="Type">Its new type. Leave out to keep the type. A DateTime turned into a Date loses its time.</param>
/// <param name="Format">
/// How dates are written, such as <c>MM/dd/yyyy</c>, when text is turned into a Date or DateTime. Leave out
/// for <c>yyyy-MM-dd</c>, with an optional time.
/// </param>
public sealed record SelectColumn(string From, string? To = null, ColumnType? Type = null, string? Format = null);

/// <summary>Input for <see cref="SelectTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="Columns">The columns of the result, in order. Can be left out with <paramref name="Drop"/>.</param>
/// <param name="KeepOthers">
/// Whether columns that aren't listed are kept. Then every column stays where it is in the table, also the renamed and
/// converted ones, and missing columns are added at the end.
/// </param>
/// <param name="Missing">What to do if a column in <paramref name="Columns"/> isn't in the table.</param>
/// <param name="Drop">Columns to remove. All others are kept, as with <paramref name="KeepOthers"/>.</param>
public sealed record SelectInput(
    Table Table,
    IReadOnlyList<SelectColumn>? Columns = null,
    bool KeepOthers = false,
    MissingColumn Missing = MissingColumn.Fail,
    IReadOnlyList<string>? Drop = null);

/// <summary>Picks, renames, reorders and converts columns. Can also make sure a table has exactly the expected columns.</summary>
[TaskType("table.select")]
public sealed class SelectTask : ITask<SelectInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(SelectInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Table;
        var sources = new List<(int? Index, Column Column, string? Format)>();
        if (input.Columns is null && input.Drop is null)
        {
            throw new ArgumentException("Name the columns to select, or the ones to drop.");
        }

        foreach (var wanted in input.Columns ?? [])
        {
            var index = input.Missing == MissingColumn.AddEmpty ? table.TryIndexOf(wanted.From) : table.IndexOf(wanted.From);
            var existing = index is { } i ? table.Columns[i] : new Column(wanted.From);
            var type = wanted.Type ?? existing.Type;
            if (wanted.Format is not null && type is not (ColumnType.Date or ColumnType.DateTime))
            {
                throw new ArgumentException($"Column '{wanted.From}' has a date format, but it becomes {type}.");
            }

            sources.Add((index, new Column(wanted.To ?? existing.Name, type), wanted.Format));
        }

        if (input.KeepOthers || input.Drop is not null)
        {
            var dropped = (input.Drop ?? []).Select(table.IndexOf).ToHashSet();
            var listed = sources.Where(s => s.Index is not null).ToLookup(s => s.Index!.Value);
            if (dropped.FirstOrDefault(listed.Contains, -1) is var both and >= 0)
            {
                throw new ArgumentException($"Column '{table.Columns[both].Name}' is both selected and dropped.");
            }

            sources =
            [
                .. Enumerable.Range(0, table.Columns.Count).Where(i => !dropped.Contains(i))
                    .SelectMany(i => listed.Contains(i) ? listed[i] : [(i, table.Columns[i], null)]),
                .. sources.Where(s => s.Index is null),
            ];
        }

        var rows = new List<IReadOnlyList<object?>>(table.Rows.Count);
        foreach (var row in table.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = new object?[sources.Count];
            for (var i = 0; i < result.Length; i++)
            {
                if (sources[i] is ({ } index, var column, var format))
                {
                    try
                    {
                        result[i] = Cell.ChangeType(row[index], column.Type, format);
                    }
                    catch (FormatException exception)
                    {
                        throw new InvalidDataException(
                            $"In row {rows.Count + 1}, column '{table.Columns[index].Name}': {exception.Message}", exception);
                    }
                }
            }

            rows.Add(result);
        }

        return Task.FromResult(Table.FromChecked(sources.Select(s => s.Column), rows));
    }
}
