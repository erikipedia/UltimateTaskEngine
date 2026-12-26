using System.Text.Json;
using System.Text.Json.Serialization;

namespace UltimateTaskEngine.Tasks;

/// <summary>Writes tables as JSON, and reads them back without changing a value.</summary>
internal sealed class TableJsonConverter : JsonConverter<Table>
{
    public override Table Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var json = JsonElement.ParseValue(ref reader);
        try
        {
            var parts = GetProperties(json, "The table", "columns", "rows");
            var columns = List(parts[0], "columns").Select(ReadColumn).ToArray();
            var rows = List(parts[1], "rows").Select((row, index) => ReadRow(row, index, columns)).ToArray();
            return new Table(columns, rows);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            throw new JsonException(exception.Message, exception);
        }
    }

    public override void Write(Utf8JsonWriter writer, Table value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteStartArray("columns");
        foreach (var column in value.Columns)
        {
            writer.WriteStartObject();
            writer.WriteString("name", column.Name);
            writer.WriteString("type", JsonNamingPolicy.CamelCase.ConvertName(column.Type.ToString()));
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteStartArray("rows");
        foreach (var row in value.Rows)
        {
            writer.WriteStartArray();
            foreach (var cell in row)
            {
                WriteCell(writer, cell);
            }

            writer.WriteEndArray();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    internal static void WriteCell(Utf8JsonWriter writer, object? cell)
    {
        switch (cell)
        {
            case null:
                writer.WriteNullValue();
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case long number:
                writer.WriteNumberValue(number);
                break;
            case decimal number:
                writer.WriteNumberValue(number);
                break;
            case double number when double.IsFinite(number):
                writer.WriteNumberValue(number);
                break;
            default:
                // Text and dates, and the numbers that JSON doesn't have: NaN and the infinities.
                writer.WriteStringValue(Cell.ToText(cell));
                break;
        }
    }

    private static Column ReadColumn(JsonElement json, int index)
    {
        var parts = GetProperties(json, $"Column {index + 1}", "name", "type");
        var name = parts[0] is { ValueKind: JsonValueKind.String } text
            ? text.GetString()!
            : throw new FormatException($"Column {index + 1} needs a 'name'.");
        return parts[1] switch
        {
            null => new Column(name),
            { ValueKind: JsonValueKind.String } type
                when Enum.TryParse<ColumnType>(type.GetString(), ignoreCase: true, out var value) && Enum.IsDefined(value) =>
                new Column(name, value),
            { } other => throw new FormatException(
                $"Column '{name}' can't have the type {other.GetRawText()}. The types are: {string.Join(", ", Enum.GetNames<ColumnType>())}."),
        };
    }

    private static object?[] ReadRow(JsonElement json, int index, Column[] columns)
    {
        var cells = List(json, $"row {index + 1}").ToArray();
        if (cells.Length != columns.Length)
        {
            throw new FormatException($"Row {index + 1} has {cells.Length} values, but there are {columns.Length} columns.");
        }

        var row = new object?[cells.Length];
        for (var i = 0; i < row.Length; i++)
        {
            try
            {
                row[i] = Cell.ChangeType(cells[i], columns[i].Type);
            }
            catch (FormatException exception)
            {
                throw new FormatException($"In row {index + 1}, column '{columns[i].Name}': {exception.Message}", exception);
            }
        }

        return row;
    }

    private static JsonElement?[] GetProperties(JsonElement json, string what, params string[] names)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException($"{what} must be a JSON object.");
        }

        var found = new JsonElement?[names.Length];
        foreach (var property in json.EnumerateObject())
        {
            var index = Array.FindIndex(names, n => n.Equals(property.Name, StringComparison.OrdinalIgnoreCase));
            if (index < 0 || found[index] is not null)
            {
                throw new FormatException($"{what} has an unknown or repeated property '{property.Name}'.");
            }

            found[index] = property.Value;
        }

        return found;
    }

    private static IEnumerable<JsonElement> List(JsonElement? json, string what) =>
        json is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray() : throw new FormatException($"A list of {what} is needed.");
}
