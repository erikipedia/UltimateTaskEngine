using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine.Tasks;

/// <summary>A field of JSON objects that becomes a column.</summary>
/// <param name="Name">The column's name, and the field's name if there's no path.</param>
/// <param name="Path">Where to find it if it's deeper, such as <c>address.city</c>. Capital and small letters matter.</param>
/// <param name="Type">The column's type. Objects and lists only fit in a text column, where they stay JSON.</param>
/// <param name="Format">How dates are written, such as <c>MM/dd/yyyy</c>.</param>
public sealed record JsonField(string Name, string? Path = null, ColumnType Type = ColumnType.Text, string? Format = null);

/// <summary>Input for <see cref="FromJsonTask"/>.</summary>
/// <param name="Text">The JSON: a list of objects, or one object for a single row.</param>
/// <param name="Fields">The fields to read. Leave out to read every field, as text.</param>
/// <param name="RowsPath">Where the list is if it's inside an object, such as <c>data.items</c>.</param>
public sealed record FromJsonInput(string Text, IReadOnlyList<JsonField>? Fields = null, string? RowsPath = null);

/// <summary>
/// Makes a table from JSON objects. Types are never guessed. An object without a field gives null, and
/// there's a warning in the log if none of them has it.
/// </summary>
[TaskType("table.from-json")]
public sealed class FromJsonTask : ITask<FromJsonInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(FromJsonInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var items = JsonFields.GetItems(input.Text, input.RowsPath);
        var fields = new JsonFields(
            input.Fields ?? [.. items.SelectMany(i => i.EnumerateObject()).Select(p => p.Name).Distinct().Select(n => new JsonField(n))]);
        var rows = new List<IReadOnlyList<object?>>(items.Count);
        fields.ReadInto(rows, items, cancellationToken);
        fields.WarnIfNeverFound(context.Logger, rows.Count);
        return Task.FromResult(Table.FromChecked(fields.Columns, rows));
    }
}

/// <summary>Input for <see cref="ToJsonTask"/>.</summary>
/// <param name="Table">The table.</param>
public sealed record ToJsonInput(Table Table);

/// <summary>Writes a table as a JSON list with one object per row. Dates and numbers JSON doesn't have (NaN) become text.</summary>
[TaskType("table.to-json")]
public sealed class ToJsonTask : ITask<ToJsonInput, string>
{
    /// <inheritdoc/>
    public Task<string> ExecuteAsync(ToJsonInput input, TaskContext context, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var row in input.Table.Rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WriteRow(writer, input.Table, row);
            }

            writer.WriteEndArray();
        }

        return Task.FromResult(Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length));
    }

    internal static string RowToJson(Table table, IReadOnlyList<object?> row)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            WriteRow(writer, table, row);
        }

        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    internal static void WriteRow(Utf8JsonWriter writer, Table table, IReadOnlyList<object?> row)
    {
        writer.WriteStartObject();
        for (var i = 0; i < row.Count; i++)
        {
            writer.WritePropertyName(table.Columns[i].Name);
            TableJsonConverter.WriteCell(writer, row[i]);
        }

        writer.WriteEndObject();
    }
}

/// <summary>Input for <see cref="ExpandObjectTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="Column">The text column that holds JSON objects.</param>
/// <param name="Fields">The fields to turn into columns.</param>
/// <param name="KeepColumn">Whether to keep the column with the JSON as well.</param>
public sealed record ExpandObjectInput(Table Table, string Column, IReadOnlyList<JsonField> Fields, bool KeepColumn = false);

/// <summary>Turns fields of JSON objects in a column into columns of their own. Where there is no object, they're null.</summary>
[TaskType("table.expand-object")]
public sealed class ExpandObjectTask : ITask<ExpandObjectInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(ExpandObjectInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Table;
        var index = table.IndexOf(input.Column);
        if (table.Columns[index].Type != ColumnType.Text)
        {
            throw new ArgumentException($"Column '{input.Column}' holds {table.Columns[index].Type}, not text with JSON objects.");
        }

        var fields = new JsonFields(input.Fields);
        var rows = new List<IReadOnlyList<object?>>(table.Rows.Count);
        foreach (var row in table.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                rows.Add(Replace(row, fields.Read((string?)row[index])));
            }
            catch (Exception exception) when (exception is FormatException or JsonException)
            {
                throw new InvalidDataException($"In row {rows.Count + 1}, column '{input.Column}': {exception.Message}", exception);
            }
        }

        fields.WarnIfNeverFound(context.Logger, rows.Count);
        return Task.FromResult(Table.FromChecked(Replace(table.Columns, fields.Columns), rows));

        T[] Replace<T>(IReadOnlyList<T> old, IReadOnlyList<T> added) =>
            [.. old.Take(input.KeepColumn ? index + 1 : index), .. added, .. old.Skip(index + 1)];
    }
}

/// <summary>Reads chosen fields of JSON objects as cells.</summary>
internal sealed class JsonFields
{
    private readonly IReadOnlyList<JsonField> _fields;
    private readonly string[][] _paths;
    private readonly bool[] _found;

    public JsonFields(IReadOnlyList<JsonField> fields)
    {
        _fields = fields;
        _paths = [.. fields.Select(f => f.Path?.Split('.') ?? [f.Name])];
        _found = new bool[fields.Count];
        Columns = [.. fields.Select(f => new Column(f.Name, f.Type))];
    }

    public IReadOnlyList<Column> Columns { get; }

    /// <summary>Finds the objects in a JSON text.</summary>
    public static IReadOnlyList<JsonElement> GetItems(string text, string? path) => GetItems(Parse(text), path);

    public static JsonElement Parse(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<JsonElement>(text);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"The text isn't valid JSON. {exception.Message}", exception);
        }
    }

    public static IReadOnlyList<JsonElement> GetItems(JsonElement json, string? path)
    {
        if (path is not null)
        {
            json = Find(json, path.Split('.')) ?? throw new InvalidDataException($"The JSON has no '{path}'.");
        }

        JsonElement[] items = json.ValueKind == JsonValueKind.Array ? [.. json.EnumerateArray()] : [json];
        var wrong = Array.FindIndex(items, i => i.ValueKind != JsonValueKind.Object);
        return wrong < 0
            ? items
            : throw new InvalidDataException($"Item {wrong + 1} of the JSON{(path is null ? "" : $" in '{path}'")} isn't an object.");
    }

    public void ReadInto(List<IReadOnlyList<object?>> rows, IReadOnlyList<JsonElement> items, CancellationToken cancellationToken)
    {
        for (var i = 0; i < items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                rows.Add(Read(items[i]));
            }
            catch (FormatException exception)
            {
                throw new InvalidDataException($"In item {i + 1} of the JSON, {exception.Message}", exception);
            }
        }
    }

    public object?[] Read(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new object?[_fields.Count];
        }

        var json = JsonSerializer.Deserialize<JsonElement>(text);
        return json.ValueKind switch
        {
            JsonValueKind.Object => Read(json),
            JsonValueKind.Null => new object?[_fields.Count],
            _ => throw new FormatException($"'{Cell.Shorten(text)}' isn't a JSON object."),
        };
    }

    /// <summary>A misspelled field would otherwise just give an empty column.</summary>
    public void WarnIfNeverFound(ILogger logger, int rows)
    {
        for (var i = 0; rows > 0 && i < _found.Length; i++)
        {
            if (!_found[i])
            {
                logger.LogWarning("None of the {Rows} JSON objects has the field {Field}", rows, string.Join('.', _paths[i]));
            }
        }
    }

    /// <summary>Follows a path. A name may have dots in it itself, such as <c>@odata.nextLink</c>.</summary>
    public static JsonElement? Find(JsonElement json, ReadOnlySpan<string> path)
    {
        if (path.IsEmpty)
        {
            return json;
        }

        if (json.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        for (var parts = 1; parts <= path.Length; parts++)
        {
            var name = parts == 1 ? path[0] : string.Join('.', path[..parts]!);
            if (json.TryGetProperty(name, out var inner) && Find(inner, path[parts..]) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    public object?[] Read(JsonElement json)
    {
        var cells = new object?[_fields.Count];
        for (var i = 0; i < cells.Length; i++)
        {
            if (Find(json, _paths[i]) is not { } value)
            {
                continue;
            }

            _found[i] = true;
            var field = _fields[i];
            try
            {
                cells[i] = field.Type == ColumnType.Text
                    && value.ValueKind is JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.Number
                    ? value.GetRawText()
                    : Cell.ChangeType(value, field.Type, field.Format);
            }
            catch (FormatException exception)
            {
                throw new FormatException($"field '{string.Join('.', _paths[i])}': {exception.Message}", exception);
            }
        }

        return cells;
    }
}
