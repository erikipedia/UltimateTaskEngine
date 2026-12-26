using System.Reflection;
using System.Text.Json;

namespace UltimateTaskEngine;

/// <summary>
/// Follows members such as <c>Rows</c> or <c>LastSuccessAt</c>: properties, or keys of dictionaries and JSON
/// objects. Capital and small letters don't matter. A member of null is null. A dictionary's own properties can't be
/// reached: otherwise a missing <c>count</c> would quietly be how many keys there are.
/// </summary>
internal static class MemberPath
{
    public static string Show(string source, IReadOnlyList<string> members) => $"{source}.{string.Join('.', members)}";

    /// <summary>The type the members lead to, or an error. Object and JSON values can only be checked when they arrive.</summary>
    public static Type? TypeOf(Type type, IReadOnlyList<string> members, string source, out string? error)
    {
        error = null;
        var current = type;
        foreach (var member in members)
        {
            var bare = Nullable.GetUnderlyingType(current) ?? current;
            if (bare == typeof(object) || bare == typeof(JsonElement))
            {
                return typeof(object);
            }

            if (DictionaryValueType(bare) is { } valueType)
            {
                current = valueType;
            }
            else if (Property(bare, member) is { } property)
            {
                current = property.PropertyType;
            }
            else
            {
                error = $"{bare} has no member '{member}', so '{Show(source, members)}' doesn't exist.";
                return null;
            }
        }

        return current;
    }

    /// <summary>The value the members lead to.</summary>
    /// <exception cref="ArgumentException">A member doesn't exist.</exception>
    public static object? ValueOf(object? value, IReadOnlyList<string> members, string source)
    {
        foreach (var member in members)
        {
            value = value switch
            {
                null => null,
                JsonElement { ValueKind: JsonValueKind.Null } => null,
                JsonElement { ValueKind: JsonValueKind.Object } json => JsonMember(json, member)
                    ?? throw Missing(source, members, member, "the JSON object"),
                JsonElement json => throw Missing(source, members, member, $"a JSON {json.ValueKind}"),
                _ when DictionaryValueType(value.GetType()) is not null => DictionaryValue(value, member, out var found)
                    ? found
                    : throw Missing(source, members, member, "the dictionary"),
                _ when Property(value.GetType(), member) is { } property => property.GetValue(value),
                _ => throw Missing(source, members, member, value.GetType().ToString()),
            };
        }

        return value;
    }

    private static PropertyInfo? Property(Type type, string name)
    {
        // An interface's own list leaves out what it inherits, such as Count on IReadOnlyList.
        var types = type.IsInterface ? [type, .. type.GetInterfaces()] : new[] { type };
        var matches = types.SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            .DistinctBy(p => (p.DeclaringType, p.Name))
            .Where(p => p.GetIndexParameters().Length == 0 && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            .ToList();

        // Exact capitals win if two properties differ only in them.
        return matches.Count == 1 ? matches[0] : matches.FirstOrDefault(p => p.Name == name);
    }

    private static Type? DictionaryValueType(Type type) =>
        (type.IsInterface ? type.GetInterfaces().Append(type) : type.GetInterfaces())
            .FirstOrDefault(i => i.IsGenericType
                && i.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>)
                && i.GetGenericArguments()[0] == typeof(string))
            ?.GetGenericArguments()[1];

    private static bool DictionaryValue(object dictionary, string key, out object? value)
    {
        var valueType = DictionaryValueType(dictionary.GetType())!;
        var keys = (IEnumerable<string>)typeof(IReadOnlyDictionary<,>).MakeGenericType(typeof(string), valueType)
            .GetProperty("Keys")!.GetValue(dictionary)!;
        var match = keys.Contains(key) ? key : keys.SingleOrDefault(k => k.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            value = null;
            return false;
        }

        value = typeof(IReadOnlyDictionary<,>).MakeGenericType(typeof(string), valueType)
            .GetProperty("Item")!.GetValue(dictionary, [match]);
        return true;
    }

    private static JsonElement? JsonMember(JsonElement json, string name)
    {
        if (json.TryGetProperty(name, out var exact))
        {
            return exact;
        }

        var matches = json.EnumerateObject().Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count == 1 ? matches[0].Value : null;
    }

    private static ArgumentException Missing(string source, IReadOnlyList<string> members, string member, string what) =>
        new($"'{Show(source, members)}' doesn't exist: {what} has no member '{member}'.");
}
