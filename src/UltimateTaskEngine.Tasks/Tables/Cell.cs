using System.Globalization;
using System.Text.Json;

namespace UltimateTaskEngine.Tasks;

/// <summary>The rules for single values. None of them depend on the machine's language or time zone.</summary>
public static class Cell
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    internal static readonly string[] DateTimeFormats =
    [
        "yyyy-MM-dd",
        "yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
        "yyyy-MM-dd' 'HH:mmK", "yyyy-MM-dd' 'HH:mm:ssK", "yyyy-MM-dd' 'HH:mm:ss.FFFFFFFK",
    ];

    /// <summary>Returns the value as the column stores it, or null if it's null or of another kind.</summary>
    internal static object? Fit(object? value, ColumnType type) => (type, value) switch
    {
        (ColumnType.Text, string)
            or (ColumnType.Integer, long)
            or (ColumnType.Decimal, decimal)
            or (ColumnType.Double, double)
            or (ColumnType.Boolean, bool)
            or (ColumnType.Date, DateOnly) => value,
        (ColumnType.DateTime, DateTime time) => time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : time,
        (ColumnType.Integer, int or short or byte or sbyte or uint or ushort) => Convert.ToInt64(value, Invariant),
        (ColumnType.Decimal, long or int or short or byte or sbyte or uint or ushort) => Convert.ToDecimal(value, Invariant),
        (ColumnType.Double, float or long or int or short or byte or sbyte or uint or ushort) => Convert.ToDouble(value, Invariant),
        _ => null,
    };

    /// <summary>Converts a value to a column's type.</summary>
    /// <param name="value">A cell, a plain .NET value or a JSON value.</param>
    /// <param name="type">The wanted type.</param>
    /// <param name="format">How dates are written, if the value is text and the type a date.</param>
    /// <exception cref="FormatException">It can't be done without changing the value's meaning.</exception>
    public static object? ChangeType(object? value, ColumnType type, string? format = null)
    {
        if (value is JsonElement json)
        {
            if (type == ColumnType.Double && json.ValueKind == JsonValueKind.Number)
            {
                // Not through decimal, which would lose digits.
                return json.GetDouble();
            }

            value = FromJson(json);
        }

        if (value is null)
        {
            return null;
        }

        try
        {
            return Fit(value, type) ?? (type, value) switch
            {
                (ColumnType.Text, _) => ToText(value),
                (_, string text) => Parse(text, type, format),
                (ColumnType.Integer, decimal number) when decimal.Truncate(number) == number => decimal.ToInt64(number),
                // Exact on purpose: only whole numbers become integers.
                // ReSharper disable once CompareOfFloatsByEqualityOperator
                (ColumnType.Integer, double number) when Math.Truncate(number) == number => checked((long)number),
                (ColumnType.Decimal, double number) => (decimal)number,
                (ColumnType.Double, decimal number) => (double)number,
                (ColumnType.DateTime, DateOnly date) => date.ToDateTime(TimeOnly.MinValue),
                (ColumnType.Date, DateTime time) => DateOnly.FromDateTime(time),
                _ => null,
            } ?? throw CannotConvert(value, type);
        }
        catch (OverflowException)
        {
            throw CannotConvert(value, type);
        }
    }

    /// <summary>Returns a fixed value from a task's settings as a cell, and its type.</summary>
    /// <param name="value">A plain .NET value or a JSON value.</param>
    /// <exception cref="ArgumentException">It's null, or of a kind that no column can hold.</exception>
    public static (object Value, ColumnType Type) Infer(object value)
    {
        value = value is JsonElement json ? FromJson(json) ?? throw new ArgumentException("The value is null.") : value;
        foreach (var type in Enum.GetValues<ColumnType>())
        {
            if (Fit(value, type) is { } cell)
            {
                return (cell, type);
            }
        }

        throw new ArgumentException($"A value of type {value.GetType()} can't be used in a table.");
    }

    /// <summary>Writes a value so that <see cref="ChangeType"/> can read it back exactly.</summary>
    internal static string ToText(object? value) => value switch
    {
        null => string.Empty,
        string text => text,
        bool flag => flag ? "true" : "false",
        DateOnly date => date.ToString("yyyy-MM-dd", Invariant),
        DateTime time => time.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", Invariant),
        IFormattable number => number.ToString(null, Invariant),
        _ => throw new ArgumentException($"A value of type {value.GetType()} can't be used in a table."),
    };

    /// <summary>Compares two values from columns of the same type. Null comes first.</summary>
    internal static int Compare(object? left, object? right, bool ignoreCase) => (left, right) switch
    {
        (null, null) => 0,
        (null, _) => -1,
        (_, null) => 1,
        (string a, string b) => string.Compare(a, b, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
        _ => ((IComparable)left).CompareTo(right),
    };

    internal static string Shorten(object? value)
    {
        var text = ToText(value);
        return text.Length <= 50 ? text : text[..50] + "...";
    }

    private static object? FromJson(JsonElement json) => json.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => json.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when json.TryGetInt64(out var integer) => integer,
        JsonValueKind.Number when json.TryGetDecimal(out var number) => number,
        JsonValueKind.Number => json.GetDouble(),
        _ => throw new FormatException("A value must be text, a number, true, false or null, not a list or an object."),
    };

    private static object? Parse(string text, ColumnType type, string? format) => type switch
    {
        // No thousands separators: "1,234" means different numbers in different countries.
        ColumnType.Integer => long.TryParse(text, NumberStyles.Integer, Invariant, out var integer) ? integer : null,
        ColumnType.Decimal => decimal.TryParse(text, NumberStyles.Float, Invariant, out var number) ? number : null,
        ColumnType.Double => double.TryParse(text, NumberStyles.Float, Invariant, out var number) ? number : null,
        ColumnType.Boolean => bool.TryParse(text, out var flag) ? flag : null,
        ColumnType.Date => DateOnly.TryParseExact(text, format ?? "yyyy-MM-dd", Invariant, DateTimeStyles.None, out var date)
            ? date
            : null,
        ColumnType.DateTime => DateTime.TryParseExact(
            text, format is null ? DateTimeFormats : [format], Invariant, DateTimeStyles.AdjustToUniversal, out var time)
            ? time
            : null,
        _ => null,
    };

    private static FormatException CannotConvert(object value, ColumnType type) =>
        new($"'{Shorten(value)}' can't be converted to {type}.");
}

/// <summary>Compares lists of cells, for matching and grouping rows.</summary>
internal sealed class CellsComparer(bool ignoreCase) : IEqualityComparer<object?[]>
{
    public bool Equals(object?[]? x, object?[]? y) =>
        x is not null && y is not null && x.AsSpan().SequenceEqual(y, new One(ignoreCase));

    public int GetHashCode(object?[] obj)
    {
        var hash = new HashCode();
        foreach (var cell in obj)
        {
            hash.Add(ignoreCase && cell is string text ? StringComparer.OrdinalIgnoreCase.GetHashCode(text) : cell?.GetHashCode() ?? 0);
        }

        return hash.ToHashCode();
    }

    private sealed class One(bool ignoreCase) : IEqualityComparer<object?>
    {
        public new bool Equals(object? x, object? y) =>
            ignoreCase && x is string a && y is string b ? a.Equals(b, StringComparison.OrdinalIgnoreCase) : object.Equals(x, y);

        public int GetHashCode(object? obj) => obj?.GetHashCode() ?? 0;
    }
}
