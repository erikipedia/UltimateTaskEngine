namespace UltimateTaskEngine.Tasks;

/// <summary>Tests rows against conditions or a formula, for every task that takes them.</summary>
internal static class RowConditions
{
    /// <summary>Checks the settings against the table's columns, and returns a test for its rows. The number is the row's position.</summary>
    /// <returns>The test, or null if there are neither conditions nor a formula.</returns>
    /// <exception cref="ArgumentException">The settings don't fit together, or don't fit the table.</exception>
    public static Func<IReadOnlyList<object?>, int, bool>? CreateTest(
        Table table,
        IReadOnlyList<FilterCondition>? conditions,
        FilterMatch match,
        string? formula,
        IReadOnlyDictionary<string, object?>? values,
        TaskContext context)
    {
        if (formula is null)
        {
            if (values is not null)
            {
                throw new ArgumentException("Values are only for a formula.");
            }

            return conditions is null ? null : CreateTest(conditions, match, table) is var test ? (row, _) => test(row) : null;
        }

        if (conditions is not null)
        {
            throw new ArgumentException("Give either conditions or a formula.");
        }

        var parsed = new Formula(formula, table, values, context.RunStartedAt);
        return parsed.Type is ColumnType.Boolean or null
            ? (row, index) => parsed.Compute(row, index) is true
            : throw new ArgumentException($"The formula '{Cell.Shorten(formula)}' gives {parsed.Type}, but true or false is needed.");
    }

    /// <summary>Checks the conditions against the table's columns, and returns a test for its rows.</summary>
    /// <exception cref="ArgumentException">There are no conditions, or one doesn't fit its column.</exception>
    public static Func<IReadOnlyList<object?>, bool> CreateTest(
        IReadOnlyList<FilterCondition> conditions, FilterMatch match, Table table)
    {
        if (conditions.Count == 0)
        {
            throw new ArgumentException("At least one condition is needed.");
        }

        var tests = conditions.Select(c => CreateTest(c, table)).ToArray();
        return match switch
        {
            FilterMatch.All => row => Array.TrueForAll(tests, t => t(row)),
            FilterMatch.Any => row => Array.Exists(tests, t => t(row)),
            _ => throw new ArgumentException($"Unknown way to combine conditions {match}."),
        };
    }

    private static Func<IReadOnlyList<object?>, bool> CreateTest(FilterCondition condition, Table table)
    {
        var index = table.IndexOf(condition.Column);
        var type = table.Columns[index].Type;
        CheckSettings(condition);
        var ignoreCase = condition.IgnoreCase;
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return condition.Operator switch
        {
            FilterOperator.IsNull => row => row[index] is null,
            FilterOperator.IsNotNull => row => row[index] is not null,
            FilterOperator.Equals => Compare(order => order == 0),
            FilterOperator.NotEquals => Compare(order => order != 0),
            FilterOperator.LessThan => Compare(order => order < 0),
            FilterOperator.LessThanOrEqual => Compare(order => order <= 0),
            FilterOperator.GreaterThan => Compare(order => order > 0),
            FilterOperator.GreaterThanOrEqual => Compare(order => order >= 0),
            FilterOperator.Contains => Search((text, part) => text.Contains(part, comparison)),
            FilterOperator.StartsWith => Search((text, part) => text.StartsWith(part, comparison)),
            FilterOperator.EndsWith => Search((text, part) => text.EndsWith(part, comparison)),
            FilterOperator.NotContains => Search((text, part) => !text.Contains(part, comparison)),
            FilterOperator.NotStartsWith => Search((text, part) => !text.StartsWith(part, comparison)),
            FilterOperator.NotEndsWith => Search((text, part) => !text.EndsWith(part, comparison)),
            FilterOperator.In => Among(wanted: true),
            FilterOperator.NotIn => Among(wanted: false),
            _ => throw new ArgumentException($"Unknown filter operator {condition.Operator}."),
        };

        Func<IReadOnlyList<object?>, bool> Compare(Func<int, bool> test)
        {
            if (condition.OtherColumn is { } name)
            {
                var other = table.IndexOf(name);
                FormulaPart[] parts = [new(type, row => row[index]), new(table.Columns[other].Type, row => row[other])];
                var what = $"The condition on column '{condition.Column}'";
                var common = FormulaRules.CommonType(parts, what)!.Value;
                var (left, right) = (FormulaRules.As(parts[0], common, what), FormulaRules.As(parts[1], common, what));
                return row => left(row) is { } a && right(row) is { } b && test(Cell.Compare(a, b, ignoreCase));
            }

            var value = Read(condition, condition.Value, type);
            return row => row[index] is { } cell && test(Cell.Compare(cell, value, ignoreCase));
        }

        Func<IReadOnlyList<object?>, bool> Search(Func<string, string, bool> test)
        {
            var other = condition.OtherColumn is { } name ? table.IndexOf(name) : (int?)null;
            if (type != ColumnType.Text || (other is { } o && table.Columns[o].Type != ColumnType.Text))
            {
                var wrong = type != ColumnType.Text ? index : other!.Value;
                throw new ArgumentException(
                    $"{condition.Operator} only works on text, but column '{table.Columns[wrong].Name}' holds {table.Columns[wrong].Type}.");
            }

            if (other is { } second)
            {
                return row => row[index] is string text && row[second] is string part && test(text, part);
            }

            var value = (string)Read(condition, condition.Value, type)!;
            return row => row[index] is string text && test(text, value);
        }

        Func<IReadOnlyList<object?>, bool> Among(bool wanted)
        {
            var values = condition.Values!.Select(v => new object?[] { Read(condition, v, type) }).ToHashSet(new CellsComparer(ignoreCase));
            return row => row[index] is { } cell && values.Contains([cell]) == wanted;
        }
    }

    private static void CheckSettings(FilterCondition condition)
    {
        var (value, values, other) = (condition.Value is not null, condition.Values is not null, condition.OtherColumn is not null);
        var problem = condition.Operator switch
        {
            FilterOperator.IsNull or FilterOperator.IsNotNull => value || values || other ? "can't have a value" : null,
            FilterOperator.In or FilterOperator.NotIn => !values || value || other ? "needs a list of values, in 'values'" : null,
            _ when values => "has a list of values, which only works with In and NotIn",
            _ when value && other => "has both a value and another column. Give one of them",
            _ => null,
        };
        if (problem is not null)
        {
            throw new ArgumentException($"The condition on column '{condition.Column}' {problem}.");
        }
    }

    private static object? Read(FilterCondition condition, object? value, ColumnType type)
    {
        try
        {
            // A null in a list is refused too: in SQL it makes NOT IN leave out every row, which surprises everyone.
            return Cell.ChangeType(value, type)
                ?? throw new ArgumentException($"The condition on column '{condition.Column}' needs a value. To find nulls, use IsNull.");
        }
        catch (FormatException exception)
        {
            throw new ArgumentException($"In the condition on column '{condition.Column}': {exception.Message}", exception);
        }
    }
}
