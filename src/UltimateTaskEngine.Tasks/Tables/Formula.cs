using System.Globalization;
using NCalc;
using NCalc.Exceptions;
using NCalc.Factories;

namespace UltimateTaskEngine.Tasks;

/// <summary>A part of a formula: its type, and how to get its value for a row.</summary>
/// <param name="Type">The type, or null if the value is always null.</param>
/// <param name="Get">Gets the value.</param>
/// <param name="Constant">The value, if it's the same for every row and written in the formula or given with it.</param>
internal sealed record FormulaPart(ColumnType? Type, Func<IReadOnlyList<object?>, object?> Get, object? Constant = null);

/// <summary>
/// An Excel-style formula over one row. Types are checked before the first row, and values follow the same rules as
/// everywhere else (<see cref="Cell"/>). NCalc only reads the text; it never works anything out.
/// </summary>
internal sealed class Formula
{
    // Excel's own limit. Together with the depth it keeps a formula from using up the stack.
    private const int MaxLength = 8192;
    private const int MaxDepth = 250;

    private readonly Table _table;
    private readonly Dictionary<string, FormulaPart> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly DateTimeOffset _now;
    private readonly FormulaPart _result;

    /// <param name="text">The formula, such as <c>IF(qty > 10, price * 0.9, price)</c>.</param>
    /// <param name="table">The table whose columns it uses.</param>
    /// <param name="values">Other values it can use by name.</param>
    /// <param name="now">What <c>NOW()</c> gives.</param>
    /// <exception cref="ArgumentException">The formula has a mistake.</exception>
    public Formula(string text, Table table, IReadOnlyDictionary<string, object?>? values, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(text);
        (_table, _now) = (table, now);
        foreach (var (name, value) in values ?? new Dictionary<string, object?>())
        {
            if (table.TryIndexOf(name) is not null)
            {
                throw new ArgumentException($"'{name}' is both a column and a value for the formula. Give the value another name.");
            }

            if (!_values.TryAdd(name, Constant(value)))
            {
                throw new ArgumentException($"More than one value for the formula is named '{name}'.");
            }
        }

        try
        {
            _result = Read(Parse(text), 0);
        }
        catch (ArgumentException exception)
        {
            throw new ArgumentException($"In the formula '{Cell.Shorten(text)}': {exception.Message}", exception);
        }
    }

    /// <summary>The result's type, or null if it's always null.</summary>
    public ColumnType? Type => _result.Type;

    /// <summary>Works out the result for a row.</summary>
    /// <exception cref="InvalidDataException">It can't be done with this row's values.</exception>
    public object? Compute(IReadOnlyList<object?> row, int index)
    {
        try
        {
            return _result.Get(row);
        }
        catch (Exception exception) when (exception is ArithmeticException or FormatException or ArgumentException)
        {
            throw new InvalidDataException($"In row {index + 1}, the formula can't be calculated. {exception.Message}", exception);
        }
    }

    private static LogicalExpression Parse(string text)
    {
        if (text.Length > MaxLength)
        {
            throw new ArgumentException($"It has {text.Length} characters, more than the {MaxLength} allowed.");
        }

        try
        {
            // Exact decimals, so 0.1 is 0.1.
            var options = new LogicalExpressionParserOptions
            {
                FloatingPointNumberType = FloatingPointNumberType.Decimal,
                IntegerNumberType = IntegerNumberType.Int64,
            };
            return LogicalExpressionFactory.Create(text, options, CultureInfo.InvariantCulture, CancellationToken.None);
        }
        catch (NCalcException exception)
        {
            var hint = text.Contains('%') ? " For a percentage, write 0.5 instead of 50%."
                : text.Contains("''", StringComparison.Ordinal) || text.Contains("\"\"", StringComparison.Ordinal) ? " For a quote inside text, use the other kind around it, or \\'."
                : " Names with spaces, dots or accents go in square brackets, such as [Order total].";
            throw new ArgumentException($"{(exception.InnerException ?? exception).Message.TrimEnd('.')}.{hint}", exception);
        }
    }

    private static FormulaPart Constant(object? value)
    {
        if (value is null or System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Null })
        {
            return new FormulaPart(null, _ => null);
        }

        var (cell, type) = Cell.Infer(value);
        return new FormulaPart(type, _ => cell, cell);
    }

    private FormulaPart Read(LogicalExpression expression, int depth)
    {
        if (depth > MaxDepth)
        {
            throw new ArgumentException($"It's nested more than {MaxDepth} levels deep. A long sum counts one level for each +; split it up.");
        }

        switch (expression)
        {
            case ValueExpression { Value: { } value }:
                return Constant(value);

            case Identifier { Name: var name }:
                return ReadName(name);

            case UnaryExpression { Type: UnaryExpressionType.Not } not:
                return FormulaRules.Not(Read(not.Expression, depth + 1));

            case UnaryExpression { Type: UnaryExpressionType.Negate } negate:
                return FormulaRules.Calculate(ColumnOperation.Subtract, Constant(0L), Read(negate.Expression, depth + 1));

            case UnaryExpression { Type: UnaryExpressionType.Positive } positive:
                return FormulaRules.Number(Read(positive.Expression, depth + 1), "+");

            case BinaryExpression { Type: BinaryExpressionType.In or BinaryExpressionType.NotIn } among:
                IReadOnlyList<LogicalExpression> list = among.RightExpression is LogicalExpressionList several ? several : [among.RightExpression];
                var found = FormulaRules.In(Read(among.LeftExpression, depth + 1), [.. list.Select(e => Read(e, depth + 1))]);
                return among.Type == BinaryExpressionType.In ? found : FormulaRules.Not(found);

            case BinaryExpression binary:
                return ReadOperator(binary.Type, Read(binary.LeftExpression, depth + 1), Read(binary.RightExpression, depth + 1));

            case Function function:
                var arguments = function.Parameters.Select(p => Read(p, depth + 1)).ToArray();
                return FormulaFunctions.Create(function.Identifier.Name, arguments, _now);

            case UnaryExpression { Type: UnaryExpressionType.Factorial }:
                throw new ArgumentException("'!' after a number isn't supported.");

            case TernaryExpression:
                throw new ArgumentException("'? :' isn't supported. Use IF(condition, then, otherwise).");

            default:
                throw new ArgumentException("It uses something that isn't supported, such as a list outside IN.");
        }
    }

    private FormulaPart ReadName(string name)
    {
        if (_table.TryIndexOf(name) is { } index)
        {
            return new FormulaPart(_table.Columns[index].Type, row => row[index]);
        }

        if (_values.TryGetValue(name, out var value))
        {
            return value;
        }

        if (name.Equals("null", StringComparison.OrdinalIgnoreCase))
        {
            return Constant(null);
        }

        var known = _table.Columns.Select(c => c.Name).Concat(_values.Keys).Select(n => $"'{n}'");
        throw new ArgumentException($"There is no column or value '{name}'. There are: {string.Join(", ", known)}.");
    }

    private static FormulaPart ReadOperator(BinaryExpressionType type, FormulaPart left, FormulaPart right) => type switch
    {
        BinaryExpressionType.Plus => FormulaRules.Calculate(ColumnOperation.Add, left, right),
        BinaryExpressionType.Minus => FormulaRules.Calculate(ColumnOperation.Subtract, left, right),
        BinaryExpressionType.Times => FormulaRules.Calculate(ColumnOperation.Multiply, left, right),
        BinaryExpressionType.Div => FormulaRules.Calculate(ColumnOperation.Divide, left, right),
        BinaryExpressionType.Exponentiation => FormulaRules.Power(left, right),
        BinaryExpressionType.Equal => FormulaRules.Compare(left, right, order => order == 0),
        BinaryExpressionType.NotEqual => FormulaRules.Compare(left, right, order => order != 0),
        BinaryExpressionType.Lesser => FormulaRules.Compare(left, right, order => order < 0),
        BinaryExpressionType.LesserOrEqual => FormulaRules.Compare(left, right, order => order <= 0),
        BinaryExpressionType.Greater => FormulaRules.Compare(left, right, order => order > 0),
        BinaryExpressionType.GreaterOrEqual => FormulaRules.Compare(left, right, order => order >= 0),
        BinaryExpressionType.And => FormulaRules.And([left, right]),
        BinaryExpressionType.Or => FormulaRules.Or([left, right]),

        // The parser knows these, but reads them differently from Excel.
        BinaryExpressionType.BitwiseAnd => throw new ArgumentException("'&' isn't supported. Join text with CONCAT(a, b)."),
        BinaryExpressionType.BitwiseXOr => throw new ArgumentException("'^' isn't supported. For a power, use ** or POWER(a, b)."),
        BinaryExpressionType.Modulo => throw new ArgumentException(
            "'%' isn't supported. For a remainder, use MOD(a, b). For a percentage, write 0.5 instead of 50%."),
        BinaryExpressionType.Like or BinaryExpressionType.NotLike => throw new ArgumentException(
            "LIKE isn't supported. Use CONTAINS, STARTSWITH or ENDSWITH."),
        BinaryExpressionType.Coalesce => throw new ArgumentException("'??' isn't supported. Use COALESCE(a, b)."),
        _ => throw new ArgumentException($"The operator {type} isn't supported."),
    };
}
