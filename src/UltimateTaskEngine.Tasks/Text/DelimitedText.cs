using System.Text;

namespace UltimateTaskEngine.Tasks;

/// <summary>Reads and writes delimited text such as CSV, following RFC 4180.</summary>
internal static class DelimitedText
{
    public static void CheckDelimiter(string delimiter)
    {
        if (delimiter is not [not ('"' or '\r' or '\n')])
        {
            throw new ArgumentException("The delimiter must be one character, and not a quote or a line break.");
        }
    }

    /// <summary>Splits text into records. A field without quotes that's empty is null; one with quotes is empty text.</summary>
    /// <returns>Each record, with the line it starts on.</returns>
    /// <exception cref="InvalidDataException">A quote isn't closed, or something follows it.</exception>
    public static IEnumerable<(int Line, List<string?> Fields)> Read(string text, char delimiter)
    {
        var position = text.StartsWith('\uFEFF') ? 1 : 0;
        var line = 1;
        while (position < text.Length)
        {
            var start = line;
            var fields = new List<string?>();
            while (true)
            {
                fields.Add(ReadField(text, delimiter, ref position, ref line));
                if (position < text.Length && text[position] == delimiter)
                {
                    position++;
                    continue;
                }

                break;
            }

            // Now at a line break or at the end.
            if (position < text.Length)
            {
                position += text[position] == '\r' && position + 1 < text.Length && text[position + 1] == '\n' ? 2 : 1;
                line++;
            }

            yield return (start, fields);
        }
    }

    public static void WriteField(StringBuilder output, string? field, char delimiter, bool quote = false)
    {
        field ??= quote ? "" : null;
        if (field is null)
        {
            return;
        }

        if (!quote && field.Length > 0 && field.AsSpan().IndexOfAny([delimiter, '"', '\r', '\n']) < 0 && field[0] != '\uFEFF')
        {
            output.Append(field);
        }
        else
        {
            output.Append('"').Append(field.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
        }
    }

    private static string? ReadField(string text, char delimiter, ref int position, ref int line)
    {
        if (position >= text.Length || text[position] != '"')
        {
            var length = text.AsSpan(position).IndexOfAny(delimiter, '\r', '\n');
            var field = length < 0 ? text[position..] : text.Substring(position, length);
            position += field.Length;
            return field.Length == 0 ? null : field;
        }

        var (start, value) = (line, new StringBuilder());
        for (position++; position < text.Length; position++)
        {
            var character = text[position];
            if (character == '"')
            {
                position++;
                if (position >= text.Length || text[position] != '"')
                {
                    return position >= text.Length || text[position] == delimiter || text[position] is '\r' or '\n'
                        ? value.ToString()
                        : throw new InvalidDataException($"On line {line}, there is text after a closing quote.");
                }
            }
            else if (character == '\n' || (character == '\r' && (position + 1 >= text.Length || text[position + 1] != '\n')))
            {
                line++;
            }

            value.Append(character);
        }

        throw new InvalidDataException($"The quote that opens on line {start} is never closed.");
    }
}
