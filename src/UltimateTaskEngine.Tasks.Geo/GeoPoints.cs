namespace UltimateTaskEngine.Tasks;

/// <summary>The two columns that say where something is, in degrees (WGS 84, as GPS gives them).</summary>
/// <param name="Latitude">The column with the latitude, from -90 (south) to 90 (north).</param>
/// <param name="Longitude">The column with the longitude, from -180 (west) to 180 (east).</param>
public sealed record GeoPoint(string Latitude = "latitude", string Longitude = "longitude");

/// <summary>What a distance is measured in.</summary>
public enum DistanceUnit
{
    /// <summary>Meters.</summary>
    Meters,

    /// <summary>Kilometers.</summary>
    Kilometers,

    /// <summary>Miles of 1609.344 m.</summary>
    Miles,

    /// <summary>Nautical miles of 1852 m.</summary>
    NauticalMiles,

    /// <summary>Feet of 0.3048 m.</summary>
    Feet,
}

/// <summary>Latitude and longitude, in degrees.</summary>
internal readonly record struct Place(double Latitude, double Longitude);

/// <summary>Distances over the surface of a round earth.</summary>
internal static class Earth
{
    /// <summary>The mean radius of the WGS 84 ellipsoid, in meters.</summary>
    private const double Radius = 6_371_008.7714;

    /// <summary>The distance in meters, by the haversine formula, which is also exact for points close together.</summary>
    public static double Distance(Place from, Place to)
    {
        // The haversine formula, where φ is latitude, λ is longitude and R is the earth's radius:
        //   h = sin²(Δφ / 2) + cos φ₁ · cos φ₂ · sin²(Δλ / 2)
        //   distance = 2R · asin(√h)
        var (latitude1, latitude2) = (double.DegreesToRadians(from.Latitude), double.DegreesToRadians(to.Latitude));
        var sinHalfLatitude = Math.Sin((latitude2 - latitude1) / 2);
        var sinHalfLongitude = Math.Sin(double.DegreesToRadians(to.Longitude - from.Longitude) / 2);
        var h = (sinHalfLatitude * sinHalfLatitude)
            + (Math.Cos(latitude1) * Math.Cos(latitude2) * sinHalfLongitude * sinHalfLongitude);

        // On opposite sides of the earth, rounding can make it a little more than 1.
        return 2 * Radius * Math.Asin(Math.Sqrt(Math.Min(1, h)));
    }

    public static double MetersPer(DistanceUnit unit) => unit switch
    {
        DistanceUnit.Meters => 1,
        DistanceUnit.Kilometers => 1000,
        DistanceUnit.Miles => 1609.344,
        DistanceUnit.NauticalMiles => 1852,
        DistanceUnit.Feet => 0.3048,
        _ => throw new ArgumentException($"Unknown unit {unit}."),
    };
}

/// <summary>Reads two columns of a table as coordinates.</summary>
internal sealed class CoordinateColumns
{
    private readonly Table _table;
    private readonly int _x;
    private readonly int _y;
    private readonly bool _isDegrees;

    /// <summary>For latitude and longitude.</summary>
    public CoordinateColumns(Table table, GeoPoint point)
        : this(table, point.Longitude, point.Latitude, isDegrees: true)
    {
    }

    /// <param name="table">The table.</param>
    /// <param name="x">The column with the longitude or easting.</param>
    /// <param name="y">The column with the latitude or northing.</param>
    /// <param name="isDegrees">Whether they're longitude and latitude, which have limits.</param>
    public CoordinateColumns(Table table, string x, string y, bool isDegrees)
    {
        (_table, _isDegrees) = (table, isDegrees);
        (_x, _y) = (Find(x), Find(y));
        if (_x == _y)
        {
            throw new ArgumentException($"Column '{x}' can't be both coordinates.");
        }
    }

    public bool Contains(int column) => column == _x || column == _y;

    /// <summary>A row's coordinates, or null if it doesn't have both.</summary>
    public (double X, double Y)? Read(int row)
    {
        var cells = _table.Rows[row];
        if (cells[_x] is null || cells[_y] is null)
        {
            return null;
        }

        return (Number(row, _x, 180), Number(row, _y, 90));
    }

    public Place? ReadPlace(int row) => Read(row) is var (x, y) ? new Place(y, x) : null;

    private int Find(string name)
    {
        var index = _table.IndexOf(name);
        return _table.Columns[index].Type is ColumnType.Double or ColumnType.Decimal or ColumnType.Integer
            ? index
            : throw new ArgumentException(
                $"Coordinates must be numbers, but column '{name}' holds {_table.Columns[index].Type}. Convert it with table.select first.");
    }

    private double Number(int row, int column, double limit)
    {
        var value = (double)Cell.ChangeType(_table.Rows[row][column], ColumnType.Double)!;
        if (!double.IsFinite(value) || (_isDegrees && Math.Abs(value) > limit))
        {
            var kind = limit > 90 ? "longitude, from -180 to 180" : "latitude, from -90 to 90";
            throw new InvalidDataException(_isDegrees
                ? $"In row {row + 1}, column '{_table.Columns[column].Name}' holds {Cell.ToText(value)}, which isn't a {kind}. Are the two columns mixed up?"
                : $"In row {row + 1}, column '{_table.Columns[column].Name}' holds {Cell.ToText(value)}, which isn't a coordinate.");
        }

        return value;
    }
}
