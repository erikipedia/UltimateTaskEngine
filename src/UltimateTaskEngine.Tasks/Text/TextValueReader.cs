using System.Globalization;
using System.Text.RegularExpressions;

namespace UltimateTaskEngine.Tasks;

/// <summary>Reads numbers and dates that people wrote, the way a stated region does. The opposite of <see cref="RegionFormat"/>.</summary>
internal sealed partial class TextValueReader
{
    /// <summary>What can't follow a number, because then it's only the start of something else, such as <c>12-345</c> or <c>12A</c>.</summary>
    public const string NumberEnd = @"(?![\p{L}\p{N}_]|[.,'’:/\-−][0-9])";

    /// <summary>The longest date that is looked for, in characters.</summary>
    private const int LongestDate = 80;

    private readonly string? _region;
    private readonly string _decimalPoint;
    private readonly string _separator;
    private readonly bool _hasPairs;
    private readonly DateTimeFormatInfo _dates;
    private readonly string[] _dateFormats = ["yyyy-MM-dd"];
    private readonly string[] _timeFormats = Cell.DateTimeFormats;

    /// <param name="region">A region such as <c>en-US</c>, or null for <c>1234.5</c> and <c>2026-12-31</c> only.</param>
    /// <exception cref="ArgumentException">There is no such region.</exception>
    public TextValueReader(string? region)
    {
        var culture = new RegionFormat(region).Culture;
        _region = region;
        _decimalPoint = Plain(culture.NumberFormat.NumberDecimalSeparator);
        _separator = region is null ? "" : Plain(culture.NumberFormat.NumberGroupSeparator);
        _hasPairs = culture.NumberFormat.NumberGroupSizes.Contains(2);
        _dates = (DateTimeFormatInfo)culture.DateTimeFormat.Clone();
        if (region is not null)
        {
            string[] dates = [.. "dD".SelectMany(culture.DateTimeFormat.GetAllDateTimePatterns).SelectMany(Loosen), .. WithMonthNames()];
            string[] times = ["H:mm", "H:mm:ss", "h:mm tt", "h:mm:ss tt"];
            _dateFormats = [.. _dateFormats.Concat(dates).Distinct()];
            _timeFormats = [.. _timeFormats
                .Concat("gGfF".SelectMany(culture.DateTimeFormat.GetAllDateTimePatterns).SelectMany(Loosen))
                .Concat(dates.SelectMany(d => times.Select(t => $"{d} {t}")))
                .Concat(dates).Distinct()];
        }

        // In a format, these stand for the region's own separator. Someone who writes MM/dd/yyyy means a slash.
        (_dates.DateSeparator, _dates.TimeSeparator) = ("/", ":");
        (_dates.AMDesignator, _dates.PMDesignator) = (Plain(_dates.AMDesignator), Plain(_dates.PMDesignator));

        // A space can only separate thousands. Otherwise "5 2026" would be one number.
        NumberPattern = $"(?>[-+−]?[.,]?[0-9]+(?:[.,'’][0-9]+{(_separator == " " ? @"|[^\S\n][0-9]{3}(?![0-9])" : "")})*)";
    }

    /// <summary>A pattern for anything that looks like a number, also if this region doesn't write it that way.</summary>
    public string NumberPattern { get; }

    /// <summary>Reads a number.</summary>
    /// <exception cref="FormatException">This region doesn't write a number that way.</exception>
    public object ReadNumber(string text, ColumnType type)
    {
        var plain = Plain(text);
        var digits = plain.TrimStart('-', '+');
        var parts = digits.Split(_decimalPoint);
        var groups = _separator.Length == 0 ? [parts[0]] : parts[0].Split(_separator);
        var isNumber = plain.Length - digits.Length <= 1
            && parts.Length <= 2
            && parts.Skip(1).Concat(groups).All(p => p.All(char.IsAsciiDigit))
            && (parts.Length == 1 ? groups[0].Length > 0 : parts[1].Length > 0)
            && (groups.Length == 1 || (groups[0].Length is >= 1 and <= 3 && groups[^1].Length == 3
                && groups.Skip(1).All(g => g.Length == 3 || (_hasPairs && g.Length == 2))));
        if (!isNumber)
        {
            throw new FormatException($"'{Cell.Shorten(text)}' isn't how {Place} writes a number.");
        }

        var sign = plain[0] == '-' ? "-" : "";
        return Cell.ChangeType($"{sign}{string.Concat(groups)}{(parts.Length == 2 ? "." + parts[1] : "")}", type)!;
    }

    /// <summary>Reads the date that a text starts with.</summary>
    /// <param name="text">The text.</param>
    /// <param name="type">Whether it's a date, or a date with a time.</param>
    /// <param name="format">How it's written, or null for the region's usual ways.</param>
    /// <param name="isWhole">Whether nothing may follow the date.</param>
    /// <returns>The date, and how it was written.</returns>
    /// <exception cref="FormatException">It doesn't start with a date in this format or region.</exception>
    public (object Value, string Text) ReadDate(string text, ColumnType type, string? format, bool isWhole)
    {
        var plain = Plain(text.Length > LongestDate + 1 ? text[..(LongestDate + 1)] : text);
        string[] formats = format is not null ? [Plain(format)] : type == ColumnType.Date ? _dateFormats : _timeFormats;
        for (var length = Math.Min(plain.Length, LongestDate); length > 0; length--)
        {
            if (length < plain.Length && (isWhole || !CanEnd(plain, length, type)))
            {
                continue;
            }

            // As it was written: a date stays the same day, whatever time zone comes after it.
            if (DateTimeOffset.TryParseExact(plain[..length], formats, _dates, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var date)
                && type == ColumnType.Date)
            {
                return (DateOnly.FromDateTime(date.DateTime), text[..length].Trim());
            }

            if (type == ColumnType.DateTime
                && DateTime.TryParseExact(plain[..length], formats, _dates, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AdjustToUniversal, out var time))
            {
                // Half a time would be wrong without anyone seeing it, such as 3:00 for 3:00 PM.
                if (RestOfTime().IsMatch(plain[length..]))
                {
                    break;
                }

                return (time, text[..length].Trim());
            }
        }

        throw new FormatException($"'{Cell.Shorten(text)}' {(isWhole ? "isn't" : "doesn't start with")} a date the way {(format is null ? Place : $"'{format}'")} writes it.");
    }

    private string Place => _region is null ? "the neutral style (1234.5 and 2026-12-31, without a region)" : _region;

    /// <summary>Whether a date can end here, rather than in the middle of a word or number.</summary>
    private static bool CanEnd(string text, int length, ColumnType type)
    {
        var next = text[length];
        var isDigitAfter = length + 1 < text.Length && char.IsAsciiDigit(text[length + 1]);
        return char.IsLetterOrDigit(next)
            ? next == 'T' && isDigitAfter && type == ColumnType.Date
            : !(isDigitAfter && next is ':' or '/' or '.' or '-');
    }

    /// <summary>One kind of space, apostrophe and minus, whichever kind was used.</summary>
    private static string Plain(string text) => string.Create(text.Length, text, (result, source) =>
    {
        for (var i = 0; i < source.Length; i++)
        {
            result[i] = source[i] switch
            {
                '’' => '\'',
                '−' => '-',
                var c when char.IsWhiteSpace(c) => ' ',
                var c => c,
            };
        }
    });

    /// <summary>The same format without required zeros, and with a year of four digits, or two if the month is a number.</summary>
    private static IEnumerable<string> Loosen(string format)
    {
        var loose = FormatParts().Replace(Plain(format), m => m.Value[0] == '\'' ? m.Value : m.Value[0] == 'y' ? "yyyy" : m.Value[..1]);
        return loose.Contains("MMM", StringComparison.Ordinal) ? [loose] : [loose, loose.Replace("yyyy", "yy", StringComparison.Ordinal)];
    }

    /// <summary>With the month's name, the order of the day and the month can't be misunderstood.</summary>
    private static IEnumerable<string> WithMonthNames() =>
        from month in (string[])["MMM", "MMMM"]
        from order in (string[])["d {0} yyyy", "{0} d yyyy", "{0} d, yyyy", "d-{0}-yyyy"]
        from day in (string[])["", "ddd ", "ddd, ", "dddd ", "dddd, "]
        select day + string.Format(CultureInfo.InvariantCulture, order, month);

    [GeneratedRegex("'[^']*'|(?<!d)dd(?!d)|(?<!M)MM(?!M)|(?<!H)HH|(?<!h)hh|y+")]
    private static partial Regex FormatParts();

    [GeneratedRegex(@"^\s*(?:[+-]\s*[0-9]|:[0-9]|[ap]\.?\s?m\b)|^\W*(?:\w+\W+)?[0-9]{1,2}(?::[0-9]{2}|\s*[ap]\.?m\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RestOfTime();
}
