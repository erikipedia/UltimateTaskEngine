namespace UltimateTaskEngine.Tasks;

/// <summary>What the operators in formulas do. As in SQL, nearly everything with a null is null.</summary>
internal static class FormulaRules
{
    /// <summary>Checks that a part is a number.</summary>
    public static FormulaPart Number(FormulaPart part, string what) => part.Type is null || Arithmetic.IsNumber(part.Type)
        ? part
        : throw new ArgumentException($"{what} needs a number, not {part.Type}.{Hint(part.Type.Value)}");

    /// <summary>Checks that a part has a type, or converts it if nothing can be lost.</summary>
    public static Func<IReadOnlyList<object?>, object?> As(FormulaPart part, ColumnType type, string what)
    {
        if (part.Type == type || part.Type is null)
        {
            return part.Get;
        }

        // Dates can only be written as text, in the formula or in JSON.
        if (part.Constant is string text && type is ColumnType.Date or ColumnType.DateTime)
        {
            object? date;
            try
            {
                date = Cell.ChangeType(text, type);
            }
            catch (FormatException exception)
            {
                throw new ArgumentException($"{what}: {exception.Message} Write dates as yyyy-MM-dd.", exception);
            }

            return _ => date;
        }

        if ((Arithmetic.IsNumber(part.Type) && type is ColumnType.Decimal or ColumnType.Double && part.Type != ColumnType.Double)
            || (part.Type, type) is (ColumnType.Date, ColumnType.DateTime))
        {
            return row => Cell.ChangeType(part.Get(row), type);
        }

        throw new ArgumentException($"{what} needs {type}, not {part.Type}.{Hint(part.Type.Value)}");
    }

    /// <summary>The one type that fits all parts, or null if all are always null.</summary>
    /// <param name="parts">The parts.</param>
    /// <param name="what">What needs them, for the message.</param>
    /// <param name="readDates">Whether a fixed text next to a date is a date, as in <c>ordered > '2026-01-31'</c>.</param>
    public static ColumnType? CommonType(IEnumerable<FormulaPart> parts, string what, bool readDates = false)
    {
        var all = parts.Where(p => p.Type is not null).ToArray();
        var hasDate = readDates && Array.Exists(all, p => p.Type is ColumnType.Date or ColumnType.DateTime);
        var types = all.Where(p => !(hasDate && p.Constant is string)).Select(p => p.Type!.Value).Distinct().ToArray();
        return types switch
        {
            [] => null,

            // The fixed text can have a time, even if the column doesn't.
            [ColumnType.Date] when all.Any(p => p.Constant is string text && text.Length > 10) => ColumnType.DateTime,
            [var one] => one,
            _ when Array.TrueForAll(types, t => Arithmetic.IsNumber(t)) =>
                types.Contains(ColumnType.Double) ? ColumnType.Double : ColumnType.Decimal,
            _ when Array.TrueForAll(types, t => t is ColumnType.Date or ColumnType.DateTime) => ColumnType.DateTime,
            _ => throw new ArgumentException($"{what} needs values of one type, not {string.Join(" and ", types)}.{Hint(types)}"),
        };
    }

    /// <summary>Makes a part that's null if any argument is, without calling the function.</summary>
    public static FormulaPart Strict(
        ColumnType type, IReadOnlyList<Func<IReadOnlyList<object?>, object?>> arguments, Func<object[], object?> calculate) =>
        new(type, row =>
        {
            var values = new object[arguments.Count];
            for (var i = 0; i < values.Length; i++)
            {
                if (arguments[i](row) is not { } value)
                {
                    return null;
                }

                values[i] = value;
            }

            return calculate(values);
        });

    public static FormulaPart Calculate(ColumnOperation operation, FormulaPart left, FormulaPart right)
    {
        if (left.Type is ColumnType.Date or ColumnType.DateTime || right.Type is ColumnType.Date or ColumnType.DateTime)
        {
            throw new ArgumentException("Dates can't be used with + - * /. Use DATEADD(date, 3, 'day') or DATEDIFF(start, end, 'day').");
        }

        Number(left, $"{operation}");
        Number(right, $"{operation}");
        if (left.Type is null || right.Type is null)
        {
            return new FormulaPart(left.Type ?? right.Type, _ => null);
        }

        var (type, combine) = Arithmetic.Prepare(operation, [left.Type.Value, right.Type.Value]);
        return Strict(type, [As(left, type, $"{operation}"), As(right, type, $"{operation}")], v => combine(v[0], v[1]));
    }

    public static FormulaPart Power(FormulaPart left, FormulaPart right) => Strict(
        ColumnType.Double,
        [As(left, ColumnType.Double, "A power"), As(right, ColumnType.Double, "A power")],
        v => Finite(Math.Pow((double)v[0], (double)v[1])));

    public static object Finite(double number) =>
        double.IsFinite(number) ? number : throw new ArithmeticException("The result isn't a number, or too large.");

    public static FormulaPart Compare(FormulaPart left, FormulaPart right, Func<int, bool> test)
    {
        if (CommonType([left, right], "A comparison", readDates: true) is not { } type)
        {
            return new FormulaPart(ColumnType.Boolean, _ => null);
        }

        return Strict(
            ColumnType.Boolean,
            [As(left, type, "A comparison"), As(right, type, "A comparison")],
            v => test(Cell.Compare(v[0], v[1], ignoreCase: false)));
    }

    public static FormulaPart In(FormulaPart value, IReadOnlyList<FormulaPart> list) => list.Count == 0
        ? throw new ArgumentException("IN needs at least one value.")
        : Or([.. list.Select(item => Compare(value, item, order => order == 0))]);

    public static FormulaPart Not(FormulaPart part) =>
        Strict(ColumnType.Boolean, [As(part, ColumnType.Boolean, "NOT")], v => !(bool)v[0]);

    public static FormulaPart And(IReadOnlyList<FormulaPart> parts) => Combine(parts, "AND", decides: false);

    public static FormulaPart Or(IReadOnlyList<FormulaPart> parts) => Combine(parts, "OR", decides: true);

    // One deciding value is enough, whatever the others are. So the rest isn't worked out, and nulls don't matter.
    private static FormulaPart Combine(IReadOnlyList<FormulaPart> parts, string name, bool decides)
    {
        var get = parts.Select(p => As(p, ColumnType.Boolean, name)).ToArray();
        return new FormulaPart(ColumnType.Boolean, row =>
        {
            var hasNull = false;
            foreach (var part in get)
            {
                var value = (bool?)part(row);
                if (value == decides)
                {
                    return decides;
                }

                hasNull |= value is null;
            }

            return hasNull ? null : !decides;
        });
    }

    private static string Hint(params ColumnType[] types) =>
        types.Contains(ColumnType.Text) ? " Text can be converted with NUMBER, INTEGER, DATE or DATETIME, and other values with TEXT." : "";
}
