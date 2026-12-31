using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine.Tasks;

/// <summary>Input for <see cref="ToGeoJsonTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="At">The columns that say where each row is. <c>latitude</c> and <c>longitude</c> if not set.</param>
public sealed record ToGeoJsonInput(Table Table, GeoPoint? At = null);

/// <summary>
/// Writes a table as GeoJSON (RFC 7946), with a point per row and the other columns as its properties. A row without
/// coordinates becomes a feature without a place.
/// </summary>
[TaskType("geo.to-geojson")]
public sealed class ToGeoJsonTask : ITask<ToGeoJsonInput, string>
{
    /// <inheritdoc/>
    public Task<string> ExecuteAsync(ToGeoJsonInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Table;
        var at = new CoordinateColumns(table, input.At ?? new GeoPoint());
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "FeatureCollection");
            writer.WriteStartArray("features");
            for (var i = 0; i < table.Rows.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteStartObject();
                writer.WriteString("type", "Feature");
                if (at.ReadPlace(i) is { } place)
                {
                    writer.WriteStartObject("geometry");
                    writer.WriteString("type", "Point");
                    writer.WriteStartArray("coordinates");
                    writer.WriteNumberValue(place.Longitude);
                    writer.WriteNumberValue(place.Latitude);
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
                else
                {
                    writer.WriteNull("geometry");
                }

                writer.WriteStartObject("properties");
                for (var c = 0; c < table.Columns.Count; c++)
                {
                    if (!at.Contains(c))
                    {
                        writer.WritePropertyName(table.Columns[c].Name);
                        TableJsonConverter.WriteCell(writer, table.Rows[i][c]);
                    }
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Task.FromResult(Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length));
    }
}

/// <summary>Input for <see cref="FromGeoJsonTask"/>.</summary>
/// <param name="Text">The GeoJSON.</param>
/// <param name="Fields">The properties to read. Leave out to read every one, as text.</param>
/// <param name="To">The names of the new columns with the coordinates. <c>latitude</c> and <c>longitude</c> if not set.</param>
/// <param name="SkipOtherShapes">Whether to leave out lines, areas and other shapes. Otherwise they're an error.</param>
public sealed record FromGeoJsonInput(
    string Text, IReadOnlyList<JsonField>? Fields = null, GeoPoint? To = null, bool SkipOtherShapes = false);

/// <summary>
/// Makes a table from the points in GeoJSON, one row per feature: its properties, then its coordinates. A height is left out.
/// A feature without a place has null coordinates.
/// </summary>
[TaskType("geo.from-geojson")]
public sealed class FromGeoJsonTask : ITask<FromGeoJsonInput, Table>
{
    private static readonly JsonElement NoProperties = JsonSerializer.SerializeToElement(new { });

    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(FromGeoJsonInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var features = GetFeatures(JsonFields.Parse(input.Text));
        var fields = new JsonFields(input.Fields ??
            [.. features.SelectMany(f => Properties(f).EnumerateObject()).Select(p => p.Name).Distinct().Select(n => new JsonField(n))]);
        var rows = new List<IReadOnlyList<object?>>(features.Count);
        for (var i = 0; i < features.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var shape = JsonFields.Find(features[i], ["geometry"]);
                if (shape is { ValueKind: JsonValueKind.Object } other && TypeOf(other) != "Point" && input.SkipOtherShapes)
                {
                    continue;
                }

                var place = ReadPoint(shape);
                rows.Add([.. fields.Read(Properties(features[i])), place?.Latitude, place?.Longitude]);
            }
            catch (FormatException exception)
            {
                throw new InvalidDataException($"In feature {i + 1} of the GeoJSON: {exception.Message}", exception);
            }
        }

        if (rows.Count < features.Count)
        {
            context.Logger.LogInformation("Left out {Count} features that aren't points", features.Count - rows.Count);
        }

        fields.WarnIfNeverFound(context.Logger, rows.Count);
        var to = input.To ?? new GeoPoint();
        return Task.FromResult(Table.FromChecked(
            [.. fields.Columns, new Column(to.Latitude, ColumnType.Double), new Column(to.Longitude, ColumnType.Double)], rows));
    }

    private static IReadOnlyList<JsonElement> GetFeatures(JsonElement json)
    {
        var type = json.ValueKind == JsonValueKind.Object ? TypeOf(json) : null;
        if (type is not ("FeatureCollection" or "Feature"))
        {
            throw new InvalidDataException("The text isn't GeoJSON with features: its type must be FeatureCollection or Feature.");
        }

        // The standard only has WGS 84 now, but older files can say otherwise, and their numbers would be taken for degrees.
        if (JsonFields.Find(json, ["crs", "properties", "name"]) is { ValueKind: JsonValueKind.String } system
            && system.GetString()! is var name
            && !name.EndsWith("CRS84", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith(":4326", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"The GeoJSON has its coordinates in {Cell.Shorten(name)}. Only longitude and latitude in WGS 84 can be read.");
        }

        if (type == "Feature")
        {
            return [json];
        }

        return json.TryGetProperty("features", out var features) && features.ValueKind == JsonValueKind.Array
            && features.EnumerateArray().All(f => f.ValueKind == JsonValueKind.Object && TypeOf(f) == "Feature")
                ? [.. features.EnumerateArray()]
                : throw new InvalidDataException("The GeoJSON has no list of features, or something in it isn't a feature.");
    }

    private static string? TypeOf(JsonElement json) =>
        json.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String ? type.GetString() : null;

    private static JsonElement Properties(JsonElement feature) =>
        feature.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object ? properties : NoProperties;

    private static Place? ReadPoint(JsonElement? shape)
    {
        if (shape is not { ValueKind: not JsonValueKind.Null } geometry)
        {
            return null;
        }

        var type = geometry.ValueKind == JsonValueKind.Object ? TypeOf(geometry) : null;
        if (type != "Point")
        {
            throw new FormatException($"It's a {Cell.Shorten(type ?? "shape without a type")}, and only points can be read. Set skipOtherShapes to leave such features out.");
        }

        // An empty list is a point without a place, which the standard allows.
        if (geometry.TryGetProperty("coordinates", out var coordinates) && coordinates.ValueKind == JsonValueKind.Array)
        {
            JsonElement[] numbers = [.. coordinates.EnumerateArray()];
            if (numbers.Length == 0)
            {
                return null;
            }

            if (numbers.Length >= 2 && Array.TrueForAll(numbers, n => n.ValueKind == JsonValueKind.Number)
                && new Place(numbers[1].GetDouble(), numbers[0].GetDouble()) is var place
                && Math.Abs(place.Latitude) <= 90 && Math.Abs(place.Longitude) <= 180)
            {
                return place;
            }
        }

        throw new FormatException("Its coordinates aren't a longitude from -180 to 180 and a latitude from -90 to 90.");
    }
}
