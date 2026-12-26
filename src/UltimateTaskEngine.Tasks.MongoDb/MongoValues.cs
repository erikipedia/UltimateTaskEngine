using System.Text.Json;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;

namespace UltimateTaskEngine.Tasks;

/// <summary>Turns cells into BSON and back, and checks what pipelines send to the server.</summary>
internal static class MongoValues
{
    // Code that runs on the server, and stages that write. Reading tasks must do neither.
    private static readonly string[] Refused = ["$where", "$function", "$accumulator", "$out", "$merge"];

    public static BsonValue ToBson(object? cell) => cell switch
    {
        null => BsonNull.Value,
        string text => new BsonString(text),
        long number => new BsonInt64(number),
        decimal number => new BsonDecimal128(new Decimal128(number)),
        double number => new BsonDouble(number),
        bool flag => flag ? BsonBoolean.True : BsonBoolean.False,

        // MongoDB has no type for dates alone.
        DateOnly date => new BsonDateTime(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)),
        DateTime time when time.Ticks % TimeSpan.TicksPerMillisecond != 0 => throw new FormatException(
            $"{time:O} has fractions of a millisecond, which MongoDB can't store. Round it first."),
        DateTime time => new BsonDateTime(time.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : time),
        _ => throw new FormatException($"A value of type {cell.GetType()} can't be sent to MongoDB."),
    };

    public static object? ToCell(BsonValue value, ColumnType type, string? format)
    {
        try
        {
            return value.BsonType switch
            {
                BsonType.Null or BsonType.Undefined => null,
                BsonType.String => Cell.ChangeType(value.AsString, type, format),
                BsonType.Int32 => Cell.ChangeType((long)value.AsInt32, type),
                BsonType.Int64 => Cell.ChangeType(value.AsInt64, type),
                BsonType.Double => Cell.ChangeType(value.AsDouble, type),
                BsonType.Decimal128 => Cell.ChangeType(Decimal128.ToDecimal(value.AsDecimal128), type),
                BsonType.Boolean => Cell.ChangeType(value.AsBoolean, type),
                BsonType.DateTime when value.AsBsonDateTime.IsValidDateTime => Cell.ChangeType(value.AsBsonDateTime.ToUniversalTime(), type),
                BsonType.ObjectId => Cell.ChangeType(value.AsObjectId.ToString(), type),
                BsonType.Binary when value.AsBsonBinaryData.SubType == BsonBinarySubType.UuidStandard =>
                    Cell.ChangeType(value.AsBsonBinaryData.ToGuid(GuidRepresentation.Standard).ToString(), type),
                BsonType.Document or BsonType.Array when type == ColumnType.Text =>
                    value.ToJson(new JsonWriterSettings { OutputMode = JsonOutputMode.RelaxedExtendedJson }),
                _ => throw new FormatException($"a {value.BsonType} value can't be held in a {type} column."),
            };
        }
        catch (OverflowException exception)
        {
            throw new FormatException($"{value} doesn't fit in a {type} column.", exception);
        }
    }

    /// <summary>Reads a document from settings: JSON text, a JSON value or a <see cref="BsonDocument"/>.</summary>
    public static BsonDocument ParseDocument(object? value, string what) => Parse(value, what) switch
    {
        BsonDocument document => document,
        _ => throw new ArgumentException($"The {what} must be a JSON object."),
    };

    /// <summary>Reads a list of documents from settings.</summary>
    public static BsonDocument[] ParseDocuments(object? value, string what) => Parse(value, what) switch
    {
        BsonArray list when list.All(v => v.IsBsonDocument) => [.. list.Select(v => v.AsBsonDocument)],
        _ => throw new ArgumentException($"The {what} must be a JSON list of objects."),
    };

    /// <summary>
    /// Puts parameters where the template says <c>{"$param": "name"}</c>. Values never become part of the query's text,
    /// so they can't change what it does.
    /// </summary>
    public static T Bind<T>(T template, IReadOnlyDictionary<string, object?>? parameters, string what)
        where T : BsonValue
    {
        parameters ??= new Dictionary<string, object?>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        var bound = (T)Bind(template, parameters, used, what);
        if (parameters.Keys.FirstOrDefault(k => !used.Contains(k)) is { } unused)
        {
            throw new ArgumentException($"The parameter '{unused}' isn't used in the {what}. Is a name misspelled?");
        }

        return bound;
    }

    public static void CheckAllowed(BsonValue value, string what)
    {
        switch (value)
        {
            case BsonDocument document:
                foreach (var element in document)
                {
                    if (Refused.Contains(element.Name, StringComparer.Ordinal))
                    {
                        throw new ArgumentException(
                            $"The {what} uses {element.Name}, which isn't allowed here: it runs code on the server or writes data.");
                    }

                    CheckAllowed(element.Value, what);
                }

                break;
            case BsonArray list:
                foreach (var item in list)
                {
                    CheckAllowed(item, what);
                }

                break;
        }
    }

    /// <summary>Checks a field path such as <c>customer.name</c>, and splits it.</summary>
    public static string[] SplitPath(string path)
    {
        var parts = path.Split('.');
        return parts.Any(p => p.Length == 0 || p.StartsWith('$'))
            ? throw new ArgumentException($"'{path}' isn't a field MongoDB can use: no part may be empty or start with $.")
            : parts;
    }

    public static BsonValue ToBson(object? cell, bool isObjectId) => isObjectId && cell is not null
        ? ObjectId.TryParse(cell as string, out var id) ? id : throw new FormatException($"'{cell}' isn't an ObjectId.")
        : ToBson(cell);

    /// <summary>Makes a document from a row. Columns with dots in their names become nested documents.</summary>
    public static BsonDocument ToDocument(string[][] paths, bool[] objectIds, IReadOnlyList<object?> row)
    {
        var document = new BsonDocument();
        for (var i = 0; i < paths.Length; i++)
        {
            // Otherwise every row without an _id would get the same one.
            if (row[i] is null && paths[i] is ["_id"])
            {
                continue;
            }

            var parent = document;
            foreach (var name in paths[i][..^1])
            {
                parent = parent.TryGetValue(name, out var child) ? child as BsonDocument ?? throw Clash() : (BsonDocument)(parent[name] = new BsonDocument());
            }

            parent[paths[i][^1]] = parent.Contains(paths[i][^1]) ? throw Clash() : ToBson(row[i], objectIds[i]);

            ArgumentException Clash() => new($"Column '{string.Join('.', paths[i])}' clashes with another column for the same field.");
        }

        return document;
    }

    /// <summary>Asks only for the fields that are read. A field inside another one that's read anyway is left out.</summary>
    public static BsonDocument Projection(IEnumerable<string[]> paths)
    {
        var names = paths.Select(p => string.Join('.', p)).Distinct().OrderBy(p => p.Length).ToList();
        var projection = new BsonDocument();
        foreach (var name in names.Where(n => !names.Any(o => n.StartsWith(o + ".", StringComparison.Ordinal))))
        {
            projection[name] = 1;
        }

        if (!projection.Contains("_id"))
        {
            projection["_id"] = 0;
        }

        return projection;
    }

    private static BsonValue Parse(object? value, string what)
    {
        var text = value switch
        {
            BsonValue bson => bson.DeepClone().ToJson(),
            JsonElement json => json.GetRawText(),
            string json => json,
            _ => throw new ArgumentException($"The {what} is missing."),
        };

        try
        {
            using var reader = new JsonReader(text);
            return BsonSerializer.Deserialize<BsonValue>(reader);
        }
        catch (FormatException exception)
        {
            throw new ArgumentException($"The {what} isn't valid JSON. {exception.Message}", exception);
        }
    }

    private static BsonValue Bind(BsonValue value, IReadOnlyDictionary<string, object?> parameters, HashSet<string> used, string what)
    {
        switch (value)
        {
            case BsonDocument { ElementCount: 1 or 2 } document when document.Contains("$param"):
                if (!document["$param"].IsString
                    || (document.ElementCount == 2 && document.GetValue("type", BsonNull.Value) != "objectId"))
                {
                    throw new ArgumentException(
                        $"In the {what}, a parameter is written {{\"$param\": \"name\"}}, or with \"type\": \"objectId\" for an ObjectId.");
                }

                var name = document["$param"].AsString;
                if (!parameters.TryGetValue(name, out var parameter))
                {
                    throw new ArgumentException($"The {what} uses the parameter '{name}', which has no value.");
                }

                used.Add(name);
                var isNull = parameter is null or JsonElement { ValueKind: JsonValueKind.Null };
                try
                {
                    return ToBson(isNull ? null : Cell.Infer(parameter!).Value, document.ElementCount == 2);
                }
                catch (FormatException exception)
                {
                    throw new ArgumentException($"Parameter '{name}': {exception.Message}", exception);
                }

            case BsonDocument document:
                return new BsonDocument(document.Select(e => new BsonElement(e.Name, Bind(e.Value, parameters, used, what))));
            case BsonArray list:
                return new BsonArray(list.Select(v => Bind(v, parameters, used, what)));
            default:
                return value;
        }
    }
}

/// <summary>Reads chosen fields of documents as cells.</summary>
internal sealed class MongoFields
{
    private readonly IReadOnlyList<JsonField> _fields;
    private readonly bool[] _found;

    public MongoFields(IReadOnlyList<JsonField>? fields)
    {
        _fields = fields is { Count: > 0 }
            ? fields
            : throw new ArgumentException("Say which fields to read, and their types. Nothing is guessed.");
        Paths = [.. fields.Select(f => MongoValues.SplitPath(f.Path ?? f.Name))];
        _found = new bool[fields.Count];
        Columns = [.. fields.Select(f => new Column(f.Name, f.Type))];
    }

    public string[][] Paths { get; }

    public IReadOnlyList<Column> Columns { get; }

    public object?[] Read(BsonDocument document, int number)
    {
        var cells = new object?[_fields.Count];
        for (var i = 0; i < cells.Length; i++)
        {
            BsonValue? value = document;
            foreach (var name in Paths[i])
            {
                value = value is BsonDocument parent && parent.TryGetValue(name, out var child) ? child : null;
            }

            if (value is null)
            {
                continue;
            }

            _found[i] = true;
            try
            {
                cells[i] = MongoValues.ToCell(value, _fields[i].Type, _fields[i].Format);
            }
            catch (FormatException exception)
            {
                throw new InvalidDataException(
                    $"In document {number}, field '{string.Join('.', Paths[i])}': {exception.Message}", exception);
            }
        }

        return cells;
    }

    /// <summary>A misspelled field would otherwise just give an empty column.</summary>
    public void WarnIfNeverFound(ILogger logger, int rows)
    {
        for (var i = 0; rows > 0 && i < _found.Length; i++)
        {
            if (!_found[i])
            {
                logger.LogWarning("None of the {Rows} documents has the field {Field}", rows, string.Join('.', Paths[i]));
            }
        }
    }
}
