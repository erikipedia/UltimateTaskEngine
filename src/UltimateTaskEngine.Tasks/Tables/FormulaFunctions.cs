using System.Globalization;
using System.Text.RegularExpressions;

namespace UltimateTaskEngine.Tasks;

/// <summary>The functions that formulas can use. None of them sees another row, the computer or the clock.</summary>
internal static partial class FormulaFunctions
{
    private static readonly string[] TimeFormats = ["H:mm", "H:mm:ss", "H:mm:ss.FFFFFFF"];

    private static readonly Dictionary<string, (int Min, int Max, Func<FormulaPart[], FormulaPart> Create)> All =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // Choices
            ["IF"] = (2, 3, a => Choose([(a[0], a[1])], a.Length == 3 ? a[2] : null, "IF")),
            ["IFS"] = (2, int.MaxValue, Ifs),
            ["SWITCH"] = (3, int.MaxValue, Switch),
            ["AND"] = (1, int.MaxValue, FormulaRules.And),
            ["OR"] = (1, int.MaxValue, FormulaRules.Or),
            ["ISNULL"] = (1, 1, a => new(ColumnType.Boolean, row => a[0].Get(row) is null)),
            ["COALESCE"] = (1, int.MaxValue, Coalesce),

            // Numbers
            ["ABS"] = (1, 1, a => Numeric("ABS", a, v => v[0] switch
            {
                long number => Math.Abs(number),
                decimal number => Math.Abs(number),
                _ => Math.Abs((double)v[0]),
            })),
            ["ROUND"] = (1, 2, a => Round("ROUND", a, RoundDirection.Nearest)),
            ["FLOOR"] = (1, 2, a => Round("FLOOR", a, RoundDirection.Floor)),
            ["CEILING"] = (1, 2, a => Round("CEILING", a, RoundDirection.Ceiling)),
            ["TRUNC"] = (1, 2, a => Round("TRUNC", a, RoundDirection.TowardZero)),
            ["MIN"] = (1, int.MaxValue, a => Extreme("MIN", a, -1)),
            ["MAX"] = (1, int.MaxValue, a => Extreme("MAX", a, 1)),
            ["MOD"] = (2, 2, a => Numeric("MOD", a, v => Remainder(v[0], v[1]))),
            ["POWER"] = (2, 2, a => FormulaRules.Power(a[0], a[1])),
            ["SQRT"] = (1, 1, a => Call(ColumnType.Double, "SQRT", a, [ColumnType.Double], v => FormulaRules.Finite(Math.Sqrt((double)v[0])))),

            // Text
            ["CONCAT"] = (1, int.MaxValue, a => new(ColumnType.Text, row => string.Concat(a.Select(p => Cell.ToText(p.Get(row)))))),
            ["LEFT"] = (2, 2, a => Call(ColumnType.Text, "LEFT", a, [ColumnType.Text, ColumnType.Integer], v => Part((string)v[0], 0, (long)v[1]))),
            ["RIGHT"] = (2, 2, a => Call(ColumnType.Text, "RIGHT", a, [ColumnType.Text, ColumnType.Integer], v =>
                Part((string)v[0], Math.Max(0, ((string)v[0]).Length - (long)v[1]), (long)v[1]))),
            ["MID"] = (3, 3, a => Call(ColumnType.Text, "MID", a, [ColumnType.Text, ColumnType.Integer, ColumnType.Integer], v =>
                (long)v[1] < 1 ? throw new ArgumentException("MID starts at 1 or later.") : Part((string)v[0], (long)v[1] - 1, (long)v[2]))),
            ["LEN"] = (1, 1, a => Call(ColumnType.Integer, "LEN", a, [ColumnType.Text], v => (long)((string)v[0]).Length)),
            ["UPPER"] = (1, 1, a => Call(ColumnType.Text, "UPPER", a, [ColumnType.Text], v => ((string)v[0]).ToUpperInvariant())),
            ["LOWER"] = (1, 1, a => Call(ColumnType.Text, "LOWER", a, [ColumnType.Text], v => ((string)v[0]).ToLowerInvariant())),
            ["TRIM"] = (1, 1, a => Call(ColumnType.Text, "TRIM", a, [ColumnType.Text], v => ((string)v[0]).Trim())),
            ["SUBSTITUTE"] = (3, 3, a => Call(ColumnType.Text, "SUBSTITUTE", a, [ColumnType.Text, ColumnType.Text, ColumnType.Text], v =>
                ((string)v[0]).Replace((string)v[1], (string)v[2], StringComparison.Ordinal))),
            ["CONTAINS"] = (2, 2, a => Call(ColumnType.Boolean, "CONTAINS", a, [ColumnType.Text, ColumnType.Text], v =>
                ((string)v[0]).Contains((string)v[1], StringComparison.Ordinal))),
            ["STARTSWITH"] = (2, 2, a => Call(ColumnType.Boolean, "STARTSWITH", a, [ColumnType.Text, ColumnType.Text], v =>
                ((string)v[0]).StartsWith((string)v[1], StringComparison.Ordinal))),
            ["ENDSWITH"] = (2, 2, a => Call(ColumnType.Boolean, "ENDSWITH", a, [ColumnType.Text, ColumnType.Text], v =>
                ((string)v[0]).EndsWith((string)v[1], StringComparison.Ordinal))),

            // Other types
            ["TEXT"] = (1, 3, Text),
            ["NUMBER"] = (1, 1, a => a[0].Type == ColumnType.Double ? a[0] : Convert(a[0], ColumnType.Decimal)),
            ["INTEGER"] = (1, 1, a => Convert(a[0], ColumnType.Integer)),
            ["DATE"] = (1, 3, a => a.Length == 3
                ? Call(ColumnType.Date, "DATE", a, [ColumnType.Integer, ColumnType.Integer, ColumnType.Integer], v =>
                    new DateOnly(checked((int)(long)v[0]), checked((int)(long)v[1]), checked((int)(long)v[2])))
                : Convert(a[0], ColumnType.Date, a.Length == 2 ? FixedText(a[1], "DATE's format") : null)),
            ["DATETIME"] = (1, 2, a => Convert(a[0], ColumnType.DateTime, a.Length == 2 ? FixedText(a[1], "DATETIME's format") : null)),
            ["WITHTIME"] = (2, 3, WithTime),

            // Dates
            ["YEAR"] = (1, 1, a => DatePart("YEAR", a[0], DateUnit.Year)),
            ["MONTH"] = (1, 1, a => DatePart("MONTH", a[0], DateUnit.Month)),
            ["DAY"] = (1, 1, a => DatePart("DAY", a[0], DateUnit.Day)),
            ["HOUR"] = (1, 1, a => DatePart("HOUR", a[0], DateUnit.Hour)),
            ["MINUTE"] = (1, 1, a => DatePart("MINUTE", a[0], DateUnit.Minute)),
            ["SECOND"] = (1, 1, a => DatePart("SECOND", a[0], DateUnit.Second)),
            ["DATEADD"] = (3, 3, DateAdd),
            ["DATEDIFF"] = (3, 3, DateDiff),
        };

    /// <exception cref="ArgumentException">There is no such function, or the arguments don't fit.</exception>
    public static FormulaPart Create(string name, FormulaPart[] arguments, DateTimeOffset now)
    {
        var isNow = name.Equals("NOW", StringComparison.OrdinalIgnoreCase);
        if (isNow || name.Equals("TODAY", StringComparison.OrdinalIgnoreCase))
        {
            object value = isNow ? now.UtcDateTime : DateOnly.FromDateTime(now.UtcDateTime);
            return arguments.Length == 0
                ? new(isNow ? ColumnType.DateTime : ColumnType.Date, _ => value)
                : throw new ArgumentException($"{name} takes no arguments.");
        }

        if (!All.TryGetValue(name, out var function))
        {
            throw new ArgumentException(
                $"There is no function '{name}'. There are: {string.Join(", ", All.Keys.Append("NOT").Append("NOW").Append("TODAY").Order(StringComparer.Ordinal))}.");
        }

        var (min, max, create) = function;
        return arguments.Length >= min && arguments.Length <= max
            ? create(arguments)
            : throw new ArgumentException(
                $"{name.ToUpperInvariant()} takes {(max == int.MaxValue ? $"at least {min}" : min == max ? $"{min}" : $"{min} to {max}")} arguments, not {arguments.Length}.");
    }

    private static FormulaPart Call(ColumnType result, string name, FormulaPart[] arguments, ColumnType[] types, Func<object[], object?> calculate) =>
        FormulaRules.Strict(result, [.. arguments.Select((a, i) => FormulaRules.As(a, types[i], name))], calculate);

    // --- choices

    private static FormulaPart Ifs(FormulaPart[] a) => a.Length % 2 == 0
        ? Choose([.. a.Chunk(2).Select(pair => (pair[0], pair[1]))], null, "IFS")
        : throw new ArgumentException("IFS takes pairs: a condition and its result. For everything else, end with true and a result.");

    private static FormulaPart Switch(FormulaPart[] a) => Choose(
        [.. a.Skip(1).Chunk(2).Where(pair => pair.Length == 2).Select(pair => (FormulaRules.Compare(a[0], pair[0], order => order == 0), pair[1]))],
        a.Length % 2 == 0 ? a[^1] : null,
        "SWITCH");

    /// <summary>The result of the first condition that holds. The others aren't worked out.</summary>
    private static FormulaPart Choose((FormulaPart Condition, FormulaPart Result)[] choices, FormulaPart? otherwise, string name)
    {
        var type = FormulaRules.CommonType([.. choices.Select(c => c.Result), .. otherwise is null ? [] : new[] { otherwise }], $"The results of {name}");
        if (type is not { } known)
        {
            return new(null, _ => null);
        }

        var pairs = choices.Select(c => (
            Holds: FormulaRules.As(c.Condition, ColumnType.Boolean, $"A condition in {name}"),
            Get: FormulaRules.As(c.Result, known, name))).ToArray();
        var last = otherwise is null ? _ => null : FormulaRules.As(otherwise, known, name);
        return new(known, row =>
        {
            foreach (var (holds, get) in pairs)
            {
                if (holds(row) is true)
                {
                    return get(row);
                }
            }

            return last(row);
        });
    }

    private static FormulaPart Coalesce(FormulaPart[] a)
    {
        if (FormulaRules.CommonType(a, "COALESCE") is not { } type)
        {
            return new(null, _ => null);
        }

        var parts = a.Select(p => FormulaRules.As(p, type, "COALESCE")).ToArray();
        return new(type, row => parts.Select(get => get(row)).FirstOrDefault(v => v is not null));
    }

    // --- numbers

    /// <summary>A function whose result has the arguments' own number type.</summary>
    private static FormulaPart Numeric(string name, FormulaPart[] a, Func<object[], object?> calculate)
    {
        var type = FormulaRules.CommonType(a.Select(p => FormulaRules.Number(p, name)), name) ?? ColumnType.Integer;
        return FormulaRules.Strict(type, [.. a.Select(p => FormulaRules.As(p, type, name))], calculate);
    }

    private static FormulaPart Round(string name, FormulaPart[] a, RoundDirection direction)
    {
        var type = FormulaRules.Number(a[0], name).Type ?? ColumnType.Integer;
        var decimals = a.Length == 2 ? FormulaRules.As(a[1], ColumnType.Integer, $"{name}'s number of decimals") : _ => 0L;
        return FormulaRules.Strict(type, [a[0].Get, decimals], v =>
        {
            Rounding.Check((long)v[1], direction);
            return Rounding.Round(v[0], (int)(long)v[1], direction);
        });
    }

    /// <summary>The smallest or largest, leaving out nulls as aggregates do.</summary>
    private static FormulaPart Extreme(string name, FormulaPart[] a, int sign)
    {
        if (FormulaRules.CommonType(a, name) is not { } type)
        {
            return new(null, _ => null);
        }

        var parts = a.Select(p => FormulaRules.As(p, type, name)).ToArray();
        return new(type, row => parts.Select(get => get(row)).Where(v => v is not null)
            .Aggregate((object?)null, (best, v) => best is null || Cell.Compare(v, best, ignoreCase: false) * sign > 0 ? v : best));
    }

    /// <summary>As in Excel, the remainder has the divisor's sign.</summary>
    private static object Remainder(object a, object b)
    {
        switch (a, b)
        {
            case (long x, long y):
                var whole = y == -1 ? 0 : x % y;
                return whole != 0 && whole < 0 != y < 0 ? whole + y : whole;
            case (decimal x, decimal y):
                var exact = x % y;
                return exact != 0 && exact < 0 != y < 0 ? exact + y : exact;
            default:
                var (p, q) = ((double)a, (double)b);
                var rest = q == 0 ? throw new DivideByZeroException() : p % q;
                return FormulaRules.Finite(rest != 0 && rest < 0 != q < 0 ? rest + q : rest);
        }
    }

    // --- text and types

    private static string Part(string text, long start, long count) => count < 0
        ? throw new ArgumentException("The number of characters can't be negative.")
        : start >= text.Length ? "" : text.Substring((int)start, (int)Math.Min(count, text.Length - start));

    private static FormulaPart Text(FormulaPart[] a)
    {
        var format = a.Length > 1 ? FixedText(a[1], "TEXT's format") : null;
        if (format is not null && a[0].Type is ColumnType.Date or ColumnType.DateTime && MonthsAsMinutes().IsMatch(format!))
        {
            throw new ArgumentException($"In the format '{format}', mm means minutes. Months are MM.");
        }

        if (a.Length == 1)
        {
            return FormulaRules.Strict(ColumnType.Text, [a[0].Get], v => Cell.ToText(v[0]));
        }

        var region = new RegionFormat(a.Length == 3 ? FixedText(a[2], "TEXT's region") : null);
        return FormulaRules.Strict(ColumnType.Text, [a[0].Get], v => region.Format(v[0], format));
    }

    // Minutes next to days or years can only be a mistake, and an easy one: Excel's formats use mm for both.
    [GeneratedRegex("y[^A-Za-z]*m|d[^A-Za-z]*m+[^A-Za-z]*y|^m+[^A-Za-z]*d+[^A-Za-z]*y")]
    private static partial Regex MonthsAsMinutes();

    private static string? FixedText(FormulaPart part, string what) => part switch
    {
        { Type: null } => null,
        { Constant: string text } => text,
        _ => throw new ArgumentException($"{what} must be a fixed text, the same for every row."),
    };

    private static FormulaPart Convert(FormulaPart part, ColumnType type, string? format = null) =>
        FormulaRules.Strict(type, [part.Get], v => Cell.ChangeType(v[0], type, format));

    // --- dates

    private static FormulaPart DatePart(string name, FormulaPart date, DateUnit unit)
    {
        CheckUnit(name, date.Type, unit);
        return Call(ColumnType.Integer, name, [date], [ColumnType.DateTime], v => Dates.Part((DateTime)v[0], unit));
    }

    /// <summary>A date with a time of day, which is text or another column's time.</summary>
    private static FormulaPart WithTime(FormulaPart[] a)
    {
        var format = a.Length == 3 ? FixedText(a[2], "WITHTIME's format") : null;
        var isText = a[1].Type is ColumnType.Text;
        return Call(ColumnType.DateTime, "WITHTIME", [a[0], a[1]], [ColumnType.DateTime, isText ? ColumnType.Text : ColumnType.DateTime], v =>
        {
            var time = v[1] is DateTime other ? TimeOnly.FromDateTime(other)
                : TimeOnly.TryParseExact(
                    (string)v[1], format is null ? TimeFormats : [format], CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed
                : throw new FormatException($"'{Cell.Shorten(v[1])}' isn't a time{(format is null ? " such as 14:30" : $" in the format {format}")}.");
            return ((DateTime)v[0]).Date + time.ToTimeSpan();
        });
    }

    private static FormulaPart DateAdd(FormulaPart[] a)
    {
        var unit = Unit(a[2]);
        CheckUnit("DATEADD", a[0].Type, unit);
        var type = a[0].Type == ColumnType.Date ? ColumnType.Date : ColumnType.DateTime;
        return Call(type, "DATEADD", [a[0], a[1]], [ColumnType.DateTime, ColumnType.Integer], v =>
        {
            try
            {
                return Cell.ChangeType(Dates.Add((DateTime)v[0], checked((int)(long)v[1]), unit), type);
            }
            catch (ArgumentOutOfRangeException exception)
            {
                throw new ArgumentException("The date is outside the years 1 to 9999.", exception);
            }
        });
    }

    private static FormulaPart DateDiff(FormulaPart[] a)
    {
        var unit = Unit(a[2]);
        return Call(ColumnType.Integer, "DATEDIFF", [a[0], a[1]], [ColumnType.DateTime, ColumnType.DateTime], v =>
            Dates.Difference((DateTime)v[0], (DateTime)v[1], unit));
    }

    private static DateUnit Unit(FormulaPart part)
    {
        var names = Enum.GetNames<DateUnit>();
        var text = FixedText(part, "The unit");
        return names.FirstOrDefault(n => n.Equals(text, StringComparison.OrdinalIgnoreCase)) is { } name
            ? Enum.Parse<DateUnit>(name)
            : throw new ArgumentException($"'{text}' isn't a unit. Use {string.Join(", ", names.Select(n => $"'{n.ToLowerInvariant()}'"))}.");
    }

    private static void CheckUnit(string name, ColumnType? type, DateUnit unit)
    {
        if (type == ColumnType.Date && unit is DateUnit.Hour or DateUnit.Minute or DateUnit.Second)
        {
            throw new ArgumentException($"{name} can't use {unit.ToString().ToLowerInvariant()}s of a date without a time. Convert it with DATETIME first.");
        }
    }
}
