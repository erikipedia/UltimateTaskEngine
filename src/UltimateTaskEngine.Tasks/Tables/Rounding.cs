using System.Globalization;

namespace UltimateTaskEngine.Tasks;

/// <summary>Rounds numbers, the same way everywhere.</summary>
internal static class Rounding
{
    /// <exception cref="ArgumentException">The number of decimals or the direction can't be used.</exception>
    public static void Check(long decimals, RoundDirection direction)
    {
        // More digits mean nothing for a double.
        if (decimals is < 0 or > 15)
        {
            throw new ArgumentException($"Can't round to {decimals} decimals. Use 0 to 15.");
        }

        if (!Enum.IsDefined(direction))
        {
            throw new ArgumentException($"Unknown round direction {direction}.");
        }
    }

    /// <summary>Rounds a long, decimal or double, and returns the same type.</summary>
    public static object Round(object number, int decimals, RoundDirection direction = RoundDirection.Nearest)
    {
        var mode = direction switch
        {
            RoundDirection.Floor => MidpointRounding.ToNegativeInfinity,
            RoundDirection.Ceiling => MidpointRounding.ToPositiveInfinity,
            RoundDirection.TowardZero => MidpointRounding.ToZero,
            _ => MidpointRounding.AwayFromZero,
        };
        return number switch
        {
            decimal value => Math.Round(value, decimals, mode),
            double value => Round(value, decimals, mode),
            _ => number,
        };
    }

    private static double Round(double value, int decimals, MidpointRounding mode)
    {
        // From here on a double has no decimals. This also covers infinity and NaN.
        if (!(Math.Abs(value) < 1L << 53))
        {
            return value;
        }

        // By the digits that people see. 1.15 is stored as slightly less, so its floor to 2 decimals would be 1.14.
        var shown = decimal.Parse(value.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);

        // Through text again, because .NET's own conversion can be off in the last digit.
        return double.Parse(Math.Round(shown, decimals, mode).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
    }
}
