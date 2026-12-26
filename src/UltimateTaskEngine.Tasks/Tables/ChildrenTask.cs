using System.Text.Json;

namespace UltimateTaskEngine.Tasks;

/// <summary>Input for <see cref="ChildrenTask"/>.</summary>
/// <param name="Table">The parent table, such as orders.</param>
/// <param name="Column">The text column that holds JSON lists of objects, such as each order's lines.</param>
/// <param name="Keys">The parent's columns to repeat in the child table, such as <c>orderId</c>, so the two can be joined.</param>
/// <param name="Fields">The fields of the objects that become columns.</param>
/// <param name="PositionColumn">The name of a new column for each item's place in its list: 1, 2, 3. Leave out for none.</param>
public sealed record ChildrenInput(
    Table Table, string Column, IReadOnlyList<string> Keys, IReadOnlyList<JsonField> Fields, string? PositionColumn = null);

/// <summary>
/// Makes a child table from lists of objects in a column: one row per object, with the parent's key columns. A list
/// that's null or empty gives no rows.
/// </summary>
/// <remarks>The parent table stays as it is; <c>table.select</c> can drop the column. For lists of plain values, use <c>table.expand-list</c>.</remarks>
[TaskType("table.children")]
public sealed class ChildrenTask : ITask<ChildrenInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(ChildrenInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Table;
        var index = table.IndexOf(input.Column);
        if (table.Columns[index].Type != ColumnType.Text)
        {
            throw new ArgumentException($"Column '{input.Column}' holds {table.Columns[index].Type}, not text with JSON lists.");
        }

        if (input.Fields.Count == 0)
        {
            throw new ArgumentException("Name at least one field to read.");
        }

        var keys = input.Keys.Select(table.IndexOf).ToArray();
        var fields = new JsonFields(input.Fields);
        var rows = new List<IReadOnlyList<object?>>();
        for (var i = 0; i < table.Rows.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = table.Rows[i];
            var position = 0L;
            try
            {
                foreach (var item in Items((string?)row[index]))
                {
                    position++;
                    rows.Add(
                    [
                        .. keys.Select(k => row[k]),
                        .. input.PositionColumn is null ? [] : new object?[] { position },
                        .. item.ValueKind == JsonValueKind.Object ? fields.Read(item) : throw new FormatException("it isn't an object."),
                    ]);
                }
            }
            catch (Exception exception) when (exception is FormatException or JsonException)
            {
                var place = position == 0 ? "" : $", item {position}";
                throw new InvalidDataException($"In row {i + 1}, column '{input.Column}'{place}: {exception.Message}", exception);
            }
        }

        fields.WarnIfNeverFound(context.Logger, rows.Count);
        return Task.FromResult(Table.FromChecked(
            [
                .. keys.Select(k => table.Columns[k]),
                .. input.PositionColumn is { } name ? [new Column(name, ColumnType.Integer)] : Array.Empty<Column>(),
                .. fields.Columns,
            ],
            rows));
    }

    private static IEnumerable<JsonElement> Items(string? list)
    {
        if (string.IsNullOrWhiteSpace(list))
        {
            return [];
        }

        var json = JsonSerializer.Deserialize<JsonElement>(list);
        return json.ValueKind switch
        {
            JsonValueKind.Array => json.EnumerateArray(),
            JsonValueKind.Null => [],
            _ => throw new FormatException($"'{Cell.Shorten(list)}' isn't a JSON list."),
        };
    }
}
