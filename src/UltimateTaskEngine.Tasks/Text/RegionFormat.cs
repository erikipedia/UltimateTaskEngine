using System.Globalization;

namespace UltimateTaskEngine.Tasks;

/// <summary>
/// Writes numbers, dates and money for people to read, the way a stated region does. For text that a program reads,
/// use <see cref="Cell.ToText"/>.
/// </summary>
internal sealed class RegionFormat
{
    private readonly CultureInfo _culture;

    /// <param name="region">
    /// A language and region, such as <c>en-US</c> or <c>de-DE</c>. Null for a neutral style, never the computer's own.
    /// </param>
    /// <exception cref="ArgumentException">There is no such region.</exception>
    public RegionFormat(string? region)
    {
        try
        {
            // This overload leaves out what the computer's user changed in the regional settings.
            _culture = region is null ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(region, predefinedOnly: true);
        }
        catch (CultureNotFoundException exception)
        {
            throw new ArgumentException($"There is no region '{region}'. Use a name such as en-US or de-DE.", exception);
        }
    }

    /// <summary>The region's settings, or the invariant ones.</summary>
    public CultureInfo Culture => _culture;

    /// <summary>Writes a number. Halves are rounded away from zero, as <c>table.round</c> does.</summary>
    /// <param name="value">A number, or null for empty text.</param>
    /// <param name="decimals">How many decimals to show, or null for as many as the number has.</param>
    /// <param name="thousands">Whether to separate groups of digits.</param>
    public string Number(object? value, int? decimals = null, bool thousands = true)
    {
        Check(decimals);
        if (value is null)
        {
            return string.Empty;
        }

        var number = Round(value, decimals);
        if (decimals is null && number is double)
        {
            return ((double)number).ToString(thousands ? "#,##0.###############" : "0.###############", _culture);
        }

        return ((IFormattable)number).ToString($"{(thousands ? 'N' : 'F')}{decimals ?? ((decimal)number).Scale}", _culture);
    }

    /// <summary>Writes an amount of money.</summary>
    /// <param name="value">A number, or null for empty text.</param>
    /// <param name="currency">What to show as the currency, such as <c>€</c> or <c>EUR</c>, or null for the region's own.</param>
    /// <param name="decimals">How many decimals to show, or null for what's usual in the region.</param>
    public string Money(object? value, string? currency = null, int? decimals = null)
    {
        Check(decimals);
        if (currency is null && (_culture.IsNeutralCulture || _culture.Equals(CultureInfo.InvariantCulture)))
        {
            throw new ArgumentException("Give a currency, or a region with a country, such as en-US.");
        }

        if (value is null)
        {
            return string.Empty;
        }

        var format = _culture.NumberFormat;
        if (currency is not null)
        {
            format = (NumberFormatInfo)format.Clone();
            format.CurrencySymbol = currency;

            // A code such as EUR needs a space, which a symbol often doesn't have.
            if (currency.Length > 0 && char.IsLetter(currency[^1]) && format.CurrencyPositivePattern is 0 or 1)
            {
                (format.CurrencyPositivePattern, format.CurrencyNegativePattern) = format.CurrencyPositivePattern == 0 ? (2, 9) : (3, 8);
            }
        }

        var places = decimals ?? format.CurrencyDecimalDigits;
        return ((IFormattable)Round(value, places)).ToString($"C{places}", format);
    }

    /// <summary>Writes a share as a percentage: 0.125 is 12.5%.</summary>
    /// <param name="value">A number, or null for empty text.</param>
    /// <param name="decimals">How many decimals to show, or null for as many as there are.</param>
    public string Percent(object? value, int? decimals = null)
    {
        Check(decimals);
        if (value is null)
        {
            return string.Empty;
        }

        // Dividing by one with many zeros takes the zeros off the end: 0.50 is 50%, not 50.00%.
        var share = ToDecimal(value) / 1.0000000000000000000000000000m;
        var places = decimals ?? Math.Clamp(share.Scale - 2, 0, 15);
        share = (decimal)Rounding.Round(share, places + 2);
        return (share == 0 ? Math.Abs(share) : share).ToString($"P{places}", _culture);
    }

    /// <summary>Writes a length of time such as <c>2h 5m</c>, rounded to seconds.</summary>
    /// <param name="value">A number, or null for empty text.</param>
    /// <param name="unit">What it counts: <c>day</c>, <c>hour</c>, <c>minute</c> or <c>second</c>.</param>
    public static string Duration(object? value, string unit)
    {
        var seconds = unit.ToLowerInvariant().TrimEnd('s') switch
        {
            "day" => 86400,
            "hour" => 3600,
            "minute" => 60,
            "second" => 1,
            _ => throw new ArgumentException($"A duration counts days, hours, minutes or seconds, not '{unit}'."),
        };
        if (value is null)
        {
            return string.Empty;
        }

        var number = ToDecimal(value);
        if (Math.Abs(number) > 1_000_000_000_000m)
        {
            throw new ArgumentException($"'{Cell.Shorten(value)}' is too long for a duration.");
        }

        var total = (long)Math.Round(number * seconds, MidpointRounding.AwayFromZero);
        var left = Math.Abs(total);
        var parts = new List<string>();
        foreach (var (length, name) in ((int, string)[])[(86400, "d"), (3600, "h"), (60, "m"), (1, "s")])
        {
            if (left / length > 0)
            {
                parts.Add($"{left / length}{name}");
            }

            left %= length;
        }

        return parts.Count == 0 ? "0s" : (total < 0 ? "-" : "") + string.Join(' ', parts);
    }

    /// <summary>Writes a date, or a date and time. The time isn't converted to another time zone.</summary>
    /// <param name="value">A date, or null for empty text.</param>
    /// <param name="format">A .NET format such as <c>d MMMM yyyy</c>, or null for the region's short style.</param>
    public string Date(object? value, string? format = null)
    {
        if (value is not (null or DateOnly or DateTime))
        {
            throw new ArgumentException($"Only dates can be written as a date, not '{Cell.Shorten(value)}'.");
        }

        if (value is null || (format is null && _culture.Equals(CultureInfo.InvariantCulture)))
        {
            return Cell.ToText(value);
        }

        try
        {
            return ((IFormattable)value).ToString(format ?? (value is DateOnly ? "d" : "g"), _culture);
        }
        catch (FormatException exception)
        {
            throw new ArgumentException($"'{format}' isn't a format for {(value is DateOnly ? "a date without a time" : "a date and time")}.", exception);
        }
    }

    /// <summary>Writes a cell with a .NET format, such as <c>0.00</c> or <c>yyyy-MM</c>.</summary>
    /// <param name="value">A cell.</param>
    /// <param name="format">The format, or null for the region's usual style.</param>
    public string Format(object value, string? format)
    {
        switch (value)
        {
            case DateOnly or DateTime:
                return Date(value, format);
            case long or decimal or double when format is null:
                return Number(value);
            case long or decimal or double:
                try
                {
                    return ((IFormattable)value).ToString(format, _culture);
                }
                catch (FormatException exception)
                {
                    throw new ArgumentException($"'{format}' isn't a format for a number.", exception);
                }

            default:
                return format is null
                    ? Cell.ToText(value)
                    : throw new ArgumentException($"Only numbers and dates can have a format, not '{Cell.Shorten(value)}'.");
        }
    }

    private static decimal ToDecimal(object value)
    {
        try
        {
            return value is long or decimal or double
                ? (decimal)Cell.ChangeType(value, ColumnType.Decimal)!
                : throw new ArgumentException($"Only numbers can be written this way, not '{Cell.Shorten(value)}'.");
        }
        catch (FormatException exception)
        {
            throw new ArgumentException(exception.Message, exception);
        }
    }

    private static void Check(int? decimals)
    {
        // More than 15 digits means nothing for a double, and .NET refuses to round to it.
        if (decimals is < 0 or > 15)
        {
            throw new ArgumentException($"Can't show {decimals} decimals. Use 0 to 15.");
        }
    }

    /// <summary>Returns a decimal or double, rounded if asked. Never minus zero, which would be written as -0.</summary>
    private static object Round(object value, int? decimals)
    {
        switch (value)
        {
            case long number:
                return (decimal)number;
            case decimal number:
                number = decimals is { } places ? (decimal)Rounding.Round(number, places) : number;
                return number == 0 ? Math.Abs(number) : number;
            case double number:
                number = decimals is { } digits ? (double)Rounding.Round(number, digits) : number;
                return number == 0 ? 0d : number;
            default:
                throw new ArgumentException($"Only numbers can be written as a number, not '{Cell.Shorten(value)}'.");
        }
    }
}
