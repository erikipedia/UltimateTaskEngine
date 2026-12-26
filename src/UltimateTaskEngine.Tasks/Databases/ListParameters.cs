using System.Collections;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace UltimateTaskEngine.Tasks;

/// <summary>Gives a command its parameters. A list becomes one parameter for each of its values.</summary>
internal static class ListParameters
{
    public static void Add(DbCommand command, DatabaseSyntax syntax, IReadOnlyDictionary<string, object?>? parameters)
    {
        var used = new HashSet<string>(
            (parameters ?? new Dictionary<string, object?>()).Keys.Select(k => WithoutPrefix(k, syntax)), StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in parameters ?? new Dictionary<string, object?>())
        {
            var name = WithoutPrefix(key, syntax);
            if (GetList(name, value) is not { } list)
            {
                var isNull = value is null or JsonElement { ValueKind: JsonValueKind.Null };
                syntax.SetValue(DatabaseValues.AddParameter(command, syntax, name), isNull ? null : Cell.Infer(value!).Value);
                continue;
            }

            var names = new List<string>();
            foreach (var item in list)
            {
                var itemName = string.Create(CultureInfo.InvariantCulture, $"{name}_{names.Count}");
                while (!used.Add(itemName))
                {
                    itemName += "x";
                }

                var parameter = DatabaseValues.AddParameter(command, syntax, itemName);
                syntax.SetValue(parameter, item);
                names.Add(parameter.ParameterName);
            }

            command.CommandText = Replace(command.CommandText, syntax, IsSqlite(command), name, string.Join(", ", names));
        }
    }

    private static string WithoutPrefix(string name, DatabaseSyntax syntax) =>
        name.StartsWith(syntax.ParameterPrefix, StringComparison.Ordinal) ? name[syntax.ParameterPrefix.Length..] : name;

    private static List<object>? GetList(string name, object? value)
    {
        IEnumerable<object?>? items = value switch
        {
            string or byte[] or IDictionary => null,
            JsonElement { ValueKind: JsonValueKind.Array } json => json.EnumerateArray().Select(e => (object?)e),
            Table { Columns.Count: 1 } table => table.Rows.Select(r => r[0]),
            Table table => throw new ArgumentException(
                $"Parameter '{name}' is a table with {table.Columns.Count} columns. For a list of values it needs exactly one, which table.select can pick."),
            IEnumerable list => list.Cast<object?>(),
            _ => null,
        };
        if (items is null)
        {
            return null;
        }

        // With a null in it, NOT IN never matches anything, which nobody expects.
        var values = items
            .Select(i => i is null or JsonElement { ValueKind: JsonValueKind.Null }
                ? throw new ArgumentException($"The list in parameter '{name}' has an empty value in it, which SQL can't look for in a list.")
                : Cell.Infer(i).Value)
            .Distinct()
            .ToList();

        // SQL has no empty list, and what comes closest gives wrong results with NOT IN.
        return values.Count > 0
            ? values
            : throw new ArgumentException($"The list in parameter '{name}' is empty, which SQL doesn't allow. Use \"when\" to skip the step then.");
    }

    // It shares its syntax settings with PostgreSQL, where [@ids] is part of an array and not a name.
    private static bool IsSqlite(DbCommand command) => command.GetType().Name.StartsWith("Sqlite", StringComparison.OrdinalIgnoreCase);

    // Leaves texts, quoted names and comments alone.
    private static string Replace(string sql, DatabaseSyntax syntax, bool isSqlite, string name, string replacement)
    {
        var text = syntax.IsMySql ? @"'(?:[^'\\]|\\.|'')*'|""(?:[^""\\]|\\.|"""")*""" : @"'(?:[^']|'')*'|""(?:[^""]|"""")*""";
        var quoted = syntax.IsSqlServer ? @"|\[(?:[^\]]|\]\])*\]" : syntax.IsMySql ? "|`[^`]*`"
            : isSqlite ? @"|\[[^\]]*\]|`[^`]*`" : "";
        var prefix = Regex.Escape(syntax.ParameterPrefix);
        var found = false;
        var result = Regex.Replace(
            sql,
            $@"{text}{quoted}|--[^\n]*|/\*.*?\*/|(?<![\w{prefix}])(?<parameter>{prefix}{Regex.Escape(name)})(?![\w$#])",
            match =>
            {
                found |= match.Groups["parameter"].Success;
                return match.Groups["parameter"].Success ? replacement : match.Value;
            },
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
        return found
            ? result
            : throw new ArgumentException($"The SQL doesn't use the list '{name}'. Write it as IN ({syntax.ParameterPrefix}{name}).");
    }
}
