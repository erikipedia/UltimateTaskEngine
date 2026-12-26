using System.Text.Json;

namespace UltimateTaskEngine.Tasks;

/// <summary>Input for <see cref="ExpandListTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="Column">The text column that holds lists.</param>
/// <param name="Separator">What separates the items. Leave out if the lists are JSON, such as <c>["a", "b"]</c>.</param>
/// <param name="Type">The type of the items.</param>
/// <param name="PositionColumn">The name of a new column for each item's place in its list: 1, 2, 3. Leave out for none.</param>
public sealed record ExpandListInput(
    Table Table, string Column, string? Separator = null, ColumnType Type = ColumnType.Text, string? PositionColumn = null);

/// <summary>
/// Makes one row for each item of a list in a column, and repeats the other columns. A row whose list is
/// null or empty is kept, with null. Items that are JSON objects or lists themselves stay JSON text.
/// </summary>
[TaskType("table.expand-list")]
public sealed class ExpandListTask : ITask<ExpandListInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(ExpandListInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Table;
        var index = table.IndexOf(input.Column);
        if (table.Columns[index].Type != ColumnType.Text)
        {
            throw new ArgumentException($"Column '{input.Column}' holds {table.Columns[index].Type}, not text with lists.");
        }

        if (input.Separator is "")
        {
            throw new ArgumentException("The separator can't be empty.");
        }

        var rows = new List<IReadOnlyList<object?>>();
        for (var i = 0; i < table.Rows.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = table.Rows[i];
            try
            {
                object?[] items = [.. Split((string?)row[index], input.Separator)];
                for (var item = 0; item < Math.Max(items.Length, 1); item++)
                {
                    object? position = items.Length == 0 ? null : item + 1L;
                    object?[] copy = input.PositionColumn is null ? [.. row] : [.. row, position];
                    copy[index] = items.Length == 0 ? null : Cell.ChangeType(items[item], input.Type);
                    rows.Add(copy);
                }
            }
            catch (Exception exception) when (exception is FormatException or JsonException)
            {
                throw new InvalidDataException($"In row {i + 1}, column '{input.Column}': {exception.Message}", exception);
            }
        }

        var columns = table.Columns.Select((c, i) => i == index ? c with { Type = input.Type } : c);
        return Task.FromResult(Table.FromChecked(
            input.PositionColumn is { } name ? columns.Append(new Column(name, ColumnType.Integer)) : columns, rows));
    }

    private static IEnumerable<object?> Split(string? list, string? separator)
    {
        if (string.IsNullOrWhiteSpace(list))
        {
            return [];
        }

        if (separator is not null)
        {
            return list.Split(separator, StringSplitOptions.TrimEntries);
        }

        var json = JsonSerializer.Deserialize<JsonElement>(list);
        return json.ValueKind == JsonValueKind.Array
            ? json.EnumerateArray().Select(item =>
                item.ValueKind is JsonValueKind.Object or JsonValueKind.Array ? item.GetRawText() : (object?)item)
            : throw new FormatException($"'{Cell.Shorten(list)}' isn't a JSON list.");
    }
}
