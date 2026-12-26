namespace UltimateTaskEngine.Tasks;

/// <summary>The four operations, the same for every task. A result that's too large and a division by zero are errors.</summary>
internal static class Arithmetic
{
    /// <summary>Returns the result's type, and how to combine two values that already have that type.</summary>
    /// <exception cref="ArgumentException">Not all types are numbers.</exception>
    public static (ColumnType Type, Func<object, object, object> Combine) Prepare(
        ColumnOperation operation, IReadOnlyCollection<ColumnType> types)
    {
        foreach (var other in types.Where(t => !IsNumber(t)))
        {
            throw new ArgumentException($"{operation} only works on numbers, not on {other}.");
        }

        var type = types.Contains(ColumnType.Double) ? ColumnType.Double
            : types.Contains(ColumnType.Decimal) || operation == ColumnOperation.Divide ? ColumnType.Decimal
            : ColumnType.Integer;
        return (type, type switch
        {
            ColumnType.Integer => (a, b) => Integers(operation, (long)a, (long)b),
            ColumnType.Decimal => (a, b) => Decimals(operation, (decimal)a, (decimal)b),
            _ => (a, b) => Doubles(operation, (double)a, (double)b),
        });
    }

    public static bool IsNumber(ColumnType? type) => type is ColumnType.Integer or ColumnType.Decimal or ColumnType.Double;

    private static long Integers(ColumnOperation operation, long a, long b) => checked(operation switch
    {
        ColumnOperation.Add => a + b,
        ColumnOperation.Subtract => a - b,
        ColumnOperation.Multiply => a * b,
        _ => throw Unknown(operation),
    });

    private static decimal Decimals(ColumnOperation operation, decimal a, decimal b) => operation switch
    {
        ColumnOperation.Add => a + b,
        ColumnOperation.Subtract => a - b,
        ColumnOperation.Multiply => a * b,
        ColumnOperation.Divide => a / b,
        _ => throw Unknown(operation),
    };

    private static double Doubles(ColumnOperation operation, double a, double b) => operation switch
    {
        ColumnOperation.Add => a + b,
        ColumnOperation.Subtract => a - b,
        ColumnOperation.Multiply => a * b,

        // Otherwise it would quietly give infinity, unlike the other number types.
        ColumnOperation.Divide => b == 0 ? throw new DivideByZeroException() : a / b,
        _ => throw Unknown(operation),
    };

    private static ArgumentException Unknown(ColumnOperation operation) => new($"Unknown column operation {operation}.");
}
