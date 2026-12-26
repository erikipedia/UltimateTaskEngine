using System.Text;

namespace UltimateTaskEngine.Tasks;

/// <summary>Input for <see cref="FromCsvTask"/>.</summary>
/// <param name="Text">The delimited text.</param>
/// <param name="Columns">The types of columns that aren't text. Types are never guessed.</param>
/// <param name="Delimiter">The character between fields.</param>
/// <param name="HasHeader">Whether the first record holds the column names. If not, they're Column1, Column2 and so on.</param>
public sealed record FromCsvInput(
    string Text, IReadOnlyList<Column>? Columns = null, string Delimiter = ",", bool HasHeader = true);

/// <summary>Reads CSV or other delimited text into a table. A record with too few or too many fields is an error.</summary>
/// <remarks>An empty field is null. An empty field in quotes is empty text.</remarks>
[TaskType("table.from-csv")]
public sealed class FromCsvTask : ITask<FromCsvInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(FromCsvInput input, TaskContext context, CancellationToken cancellationToken)
    {
        DelimitedText.CheckDelimiter(input.Delimiter);
        Table? header = null;
        var rows = new List<IReadOnlyList<object?>>();
        foreach (var (line, fields) in DelimitedText.Read(input.Text, input.Delimiter[0]))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (header is null)
            {
                header = ReadHeader(input, fields);
                if (input.HasHeader)
                {
                    continue;
                }
            }

            // With several columns, an empty line can't be a record. Many files end with a few.
            if (fields is [null] && header.Columns.Count > 1)
            {
                continue;
            }

            if (fields.Count != header.Columns.Count)
            {
                throw new InvalidDataException(
                    $"The record on line {line} has {fields.Count} fields, but there are {header.Columns.Count} columns.");
            }

            rows.Add([.. fields.Select((field, i) => Convert(field, header.Columns[i], line))]);
        }

        return header is null
            ? throw new InvalidDataException("The text is empty, so there are no columns.")
            : Task.FromResult(Table.FromChecked(header.Columns, rows));
    }

    private static Table ReadHeader(FromCsvInput input, List<string?> fields)
    {
        var names = fields.Select((field, i) => input.HasHeader
            ? field ?? throw new InvalidDataException($"Column {i + 1} has no name in the header.")
            : $"Column{i + 1}");
        var columns = Table.FromChecked(names.Select(n => new Column(n)), []);
        var types = (input.Columns ?? []).ToDictionary(c => columns.IndexOf(c.Name), c => c.Type);
        return Table.FromChecked(columns.Columns.Select((c, i) => c with { Type = types.GetValueOrDefault(i, c.Type) }), []);
    }

    private static object? Convert(string? field, Column column, int line)
    {
        try
        {
            return Cell.ChangeType(field, column.Type);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException($"On line {line}, column '{column.Name}': {exception.Message}", exception);
        }
    }
}

/// <summary>Input for <see cref="ToCsvTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="Delimiter">The character between fields.</param>
/// <param name="IncludeHeader">Whether the first record holds the column names.</param>
/// <param name="QuoteAll">Whether to put quotes around every field, for systems that expect it. Null and empty text then look the same.</param>
/// <param name="SafeForSpreadsheets">
/// Whether to put a <c>'</c> before text that a spreadsheet program would run as a formula: text that starts with
/// <c>=</c>, <c>+</c>, <c>-</c>, <c>@</c>, a tab or a line break. This changes the values, so leave it off for other programs.
/// </param>
public sealed record ToCsvInput(
    Table Table, string Delimiter = ",", bool IncludeHeader = true, bool QuoteAll = false, bool SafeForSpreadsheets = false);

/// <summary>Writes a table as CSV or other delimited text. <see cref="FromCsvTask"/> reads it back unchanged.</summary>
/// <remarks>
/// Values are written as they are. A spreadsheet program may run text that starts with <c>=</c> as a formula, so use
/// <c>SafeForSpreadsheets</c> for text from people you don't trust.
/// </remarks>
[TaskType("table.to-csv")]
public sealed class ToCsvTask : ITask<ToCsvInput, string>
{
    /// <inheritdoc/>
    public Task<string> ExecuteAsync(ToCsvInput input, TaskContext context, CancellationToken cancellationToken)
    {
        DelimitedText.CheckDelimiter(input.Delimiter);
        var output = new StringBuilder();
        if (input.IncludeHeader)
        {
            WriteRecord(input.Table.Columns.Select(c => Safe(c.Name)));
        }

        foreach (var row in input.Table.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WriteRecord(row.Select(cell => cell is null ? null : cell is string text ? Safe(text) : Cell.ToText(cell)));
        }

        return Task.FromResult(output.ToString());

        string Safe(string text) =>
            input.SafeForSpreadsheets && text is ['=' or '+' or '-' or '@' or '\t' or '\r' or '\n', ..] ? "'" + text : text;

        void WriteRecord(IEnumerable<string?> fields)
        {
            var isFirst = true;
            foreach (var field in fields)
            {
                if (!isFirst)
                {
                    output.Append(input.Delimiter);
                }

                DelimitedText.WriteField(output, field, input.Delimiter[0], input.QuoteAll);
                isFirst = false;
            }

            output.Append("\r\n");
        }
    }
}
