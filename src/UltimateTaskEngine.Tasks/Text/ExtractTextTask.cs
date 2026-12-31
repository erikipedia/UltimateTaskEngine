using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine.Tasks;

/// <summary>Which one to take if a value is in the text more than once.</summary>
public enum WhichValue
{
    /// <summary>The first.</summary>
    First,

    /// <summary>The last.</summary>
    Last,

    /// <summary>None: it's an error.</summary>
    Fail,
}

/// <summary>What to do with a value that is there but can't be read, such as a date of 31 February.</summary>
public enum UnreadableValue
{
    /// <summary>Fail.</summary>
    Fail,

    /// <summary>Make it null, with a warning in the log.</summary>
    Null,
}

/// <summary>A value to find in a text. It needs either <paramref name="Find"/> or <paramref name="Pattern"/>.</summary>
/// <param name="Name">The name of the column that it goes to.</param>
/// <param name="Find">
/// The words around the value, with <c>{text}</c>, <c>{number}</c> or <c>{date}</c> in its place, such as
/// <c>Order Id: {number}</c>. Extra spaces don't matter, nor do capital and small letters. <c>{text}</c> goes on until the
/// words after it, or else the end of the line.
/// </param>
/// <param name="Pattern">
/// A .NET regular expression, for harder cases. The value is the group called <c>value</c>, or else the first group, or else
/// everything that matches. Capital and small letters don't matter, and <c>^</c> and <c>$</c> are the start and end of a line.
/// </param>
/// <param name="Type">
/// The column's type. Leave out for a decimal with <c>{number}</c>, a date with <c>{date}</c>, and text otherwise. With
/// text, a number stays as it's written, so that <c>00123</c> keeps its zeros.
/// </param>
/// <param name="Format">How dates are written, such as <c>MM/dd/yyyy</c>. Leave out for the usual ways in the region.</param>
/// <param name="Which">Which one to take if there are several.</param>
public sealed record TextValue(
    string Name,
    string? Find = null,
    string? Pattern = null,
    ColumnType? Type = null,
    string? Format = null,
    WhichValue Which = WhichValue.First);

/// <summary>Input for <see cref="ExtractTextTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="Column">The column with the texts.</param>
/// <param name="Values">The values to find.</param>
/// <param name="Region">
/// How numbers and dates are written, such as <c>en-US</c> or <c>de-DE</c>. Leave out for <c>1234.5</c> and <c>2026-12-31</c>.
/// </param>
/// <param name="KeepColumn">Whether to keep the column with the text as well.</param>
/// <param name="Unreadable">What to do with a value that is there but can't be read.</param>
public sealed record ExtractTextInput(
    Table Table,
    string Column,
    IReadOnlyList<TextValue> Values,
    string? Region = null,
    bool KeepColumn = false,
    UnreadableValue Unreadable = UnreadableValue.Fail);

/// <summary>
/// Finds values in texts, such as emails, and turns them into columns. A value that isn't there is null, and there's a warning
/// in the log if no text has it.
/// </summary>
[TaskType("table.extract-text")]
public sealed class ExtractTextTask : ITask<ExtractTextInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(ExtractTextInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Table;
        var index = table.IndexOf(input.Column);
        if (table.Columns[index].Type != ColumnType.Text)
        {
            throw new ArgumentException($"Column '{input.Column}' holds {table.Columns[index].Type}, not text.");
        }

        if (!Enum.IsDefined(input.Unreadable))
        {
            throw new ArgumentException($"Unknown choice {input.Unreadable} for unreadable values.");
        }

        if (input.Values.Count == 0)
        {
            throw new ArgumentException("Name the values to find.");
        }

        var reader = new TextValueReader(input.Region);
        var finders = input.Values.Select(v => new TextFinder(v, reader)).ToList();
        var found = new bool[finders.Count];
        var rows = new List<IReadOnlyList<object?>>(table.Rows.Count);
        foreach (var row in table.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = ((string?)row[index])?.ReplaceLineEndings("\n");
            var values = new object?[finders.Count];
            for (var i = 0; i < values.Length && text is not null; i++)
            {
                try
                {
                    values[i] = finders[i].Find(text);
                    found[i] |= values[i] is not null;
                }
                catch (FormatException exception) when (input.Unreadable == UnreadableValue.Null)
                {
                    found[i] = true;
                    context.Logger.LogWarning("Value {Name} in row {Row} is null: {Reason}", input.Values[i].Name, rows.Count + 1, exception.Message);
                }
                catch (Exception exception) when (exception is FormatException or InvalidDataException)
                {
                    throw new InvalidDataException($"In row {rows.Count + 1}, value '{input.Values[i].Name}': {exception.Message}", exception);
                }
            }

            rows.Add(Replace(row, values));
        }

        for (var i = 0; i < found.Length && rows.Count > 0; i++)
        {
            if (!found[i])
            {
                context.Logger.LogWarning("None of the {Count} texts has the value {Name}", rows.Count, input.Values[i].Name);
            }
        }

        return Task.FromResult(Table.FromChecked(Replace(table.Columns, [.. finders.Select(f => f.Column)]), rows));

        T[] Replace<T>(IReadOnlyList<T> old, IReadOnlyList<T> added) =>
            [.. old.Take(input.KeepColumn ? index + 1 : index), .. added, .. old.Skip(index + 1)];
    }
}

/// <summary>Finds one value in texts whose lines end with <c>\n</c>.</summary>
internal sealed partial class TextFinder
{
    /// <summary>How long one search may take. Some patterns take practically forever on some texts.</summary>
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(2);

    private readonly TextValue _value;
    private readonly TextValueReader _reader;
    private readonly Regex _regex;
    private readonly int _group;
    private readonly bool _isDate;

    public TextFinder(TextValue value, TextValueReader reader)
    {
        (_value, _reader) = (value, reader);
        if (value.Find is null == value.Pattern is null)
        {
            throw new ArgumentException($"Value '{value.Name}' needs either words to find or a pattern.");
        }

        if (!Enum.IsDefined(value.Which) || (value.Type is { } wanted && !Enum.IsDefined(wanted)))
        {
            throw new ArgumentException($"Value '{value.Name}' has an unknown type, or an unknown choice of which one to take.");
        }

        var (pattern, token) = value.Find is null ? (value.Pattern!, "text") : ToPattern(value.Name, value.Find, reader);
        var type = value.Type ?? token switch
        {
            "number" => ColumnType.Decimal,
            "date" => ColumnType.Date,
            _ => ColumnType.Text,
        };
        var isDateType = type is ColumnType.Date or ColumnType.DateTime;
        if ((token == "number" && type is not (ColumnType.Text or ColumnType.Integer or ColumnType.Decimal or ColumnType.Double))
            || (token == "date" && type != ColumnType.Text && !isDateType))
        {
            throw new ArgumentException($"Value '{value.Name}' is a {token}, which can't become {type}.");
        }

        if (value.Format is not null && token != "date" && !isDateType)
        {
            throw new ArgumentException($"Value '{value.Name}' has a date format, but it isn't a date.");
        }

        _isDate = token == "date";
        Column = new Column(value.Name, type);
        try
        {
            _regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline, TimeLimit);
        }
        catch (ArgumentException exception)
        {
            throw new ArgumentException($"The pattern of value '{value.Name}' is wrong: {exception.Message}", exception);
        }

        var groups = _regex.GetGroupNumbers();
        _group = _regex.GroupNumberFromName("value") is var named and >= 0 ? named : groups.Length > 1 ? groups[1] : 0;
    }

    public Column Column { get; }

    /// <returns>The value, or null if it isn't there.</returns>
    /// <exception cref="FormatException">It's there but can't be read.</exception>
    /// <exception cref="InvalidDataException">There are several, or the search takes too long.</exception>
    public object? Find(string text)
    {
        string? found = null;
        try
        {
            for (var match = _regex.Match(text); match.Success; match = match.NextMatch())
            {
                var value = match.Groups[_group].Value.Trim();
                if (value.Length == 0 || (_isDate && !value.Any(char.IsAsciiDigit)))
                {
                    continue;
                }

                if (found is not null && _value.Which == WhichValue.Fail)
                {
                    throw new InvalidDataException("It's in the text more than once.");
                }

                found = value;
                if (_value.Which == WhichValue.First)
                {
                    break;
                }
            }
        }
        catch (RegexMatchTimeoutException exception)
        {
            throw new InvalidDataException($"The search took more than {TimeLimit.TotalSeconds:0} seconds. Make the pattern simpler.", exception);
        }

        return found is null ? null : Column.Type switch
        {
            ColumnType.Date or ColumnType.DateTime => _reader.ReadDate(found, Column.Type, _value.Format, isWhole: !_isDate).Value,
            ColumnType.Text when _isDate => _reader.ReadDate(found, ColumnType.DateTime, _value.Format, isWhole: false).Text,
            ColumnType.Integer or ColumnType.Decimal or ColumnType.Double => _reader.ReadNumber(found, Column.Type),
            _ => Cell.ChangeType(found, Column.Type),
        };
    }

    /// <summary>Turns words with a token into a regular expression with the value as its only group.</summary>
    private static (string Pattern, string Token) ToPattern(string name, string find, TextValueReader reader)
    {
        var tokens = TokenPattern().Matches(find);
        if (tokens.Count != 1 || tokens[0].Groups[1].Value.ToLowerInvariant() is not ("text" or "number" or "date"))
        {
            throw new ArgumentException($"Value '{name}' must have exactly one of {{text}}, {{number}} and {{date}} in '{find}'.");
        }

        var token = tokens[0].Groups[1].Value.ToLowerInvariant();
        var before = Words(find[..tokens[0].Index], isBefore: true);
        var after = Words(find[(tokens[0].Index + tokens[0].Length)..], isBefore: false);
        if (before.Length == 0 && after.Length == 0)
        {
            throw new ArgumentException($"Value '{name}' needs words before or after {{{token}}}, to know where it is.");
        }

        // Text and dates go on until the words after them. How much of it is a date is seen when it's read.
        var value = token == "number"
            ? (before.Length == 0 ? @"(?<![\p{L}\p{N}.,'’\-])" : "") + $"({reader.NumberPattern})" + (after.Length == 0 ? TextValueReader.NumberEnd : "")
            : after.Length == 0 ? @"(\S[^\n]*)" : @"(\S[^\n]*?)";
        return (before + value + after, token);
    }

    /// <summary>Makes a pattern for the words before or after a token. There may be more spaces than in the words, but not fewer.</summary>
    private static string Words(string text, bool isBefore)
    {
        const string wordEnd = @"(?![\p{L}\p{N}])";
        var pattern = new StringBuilder();
        var last = '\0';
        var hasSpace = false;
        var hasLineEnd = false;
        foreach (var c in text.ReplaceLineEndings("\n"))
        {
            if (char.IsWhiteSpace(c))
            {
                hasSpace = true;
                hasLineEnd |= c == '\n';
                continue;
            }

            if (last == '\0' && isBefore)
            {
                // "Id" must not match the end of "Paid".
                pattern.Append(char.IsLetterOrDigit(c) ? @"(?<![\p{L}\p{N}])" : "");
            }
            else
            {
                AppendGap(char.IsLetterOrDigit(c), isInWord: last != '\0');
            }

            pattern.Append(Regex.Escape(c.ToString()));
            (last, hasSpace, hasLineEnd) = (c, false, false);
        }

        if (last != '\0' && isBefore)
        {
            AppendGap(isWord: true);
        }
        else if (char.IsLetterOrDigit(last))
        {
            pattern.Append(wordEnd);
        }

        return pattern.ToString();

        void AppendGap(bool isWord, bool isInWord = false)
        {
            // The token counts as a word, which may touch another one.
            var isBetweenWords = isWord && (last == '\0' || char.IsLetterOrDigit(last));
            pattern.Append(hasLineEnd ? @"\s*\n\s*"
                : !isBetweenWords ? @"[^\S\n]*"
                : hasSpace ? @"[^\S\n]+"
                : isInWord ? "" : @"[^\S\n]*");
        }
    }

    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex TokenPattern();
}
