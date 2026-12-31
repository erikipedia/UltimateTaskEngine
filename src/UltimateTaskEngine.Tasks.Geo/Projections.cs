using DotSpatial.Projections;

namespace UltimateTaskEngine.Tasks;

/// <summary>
/// Converts coordinates between two systems. The only place that uses the projection library, so that it can be replaced.
/// </summary>
/// <remarks>
/// The library gives wrong results for some systems without an error, by hundreds of meters or more. So only systems that were
/// compared with another program are accepted (epsg-codes.txt). And it's always done by way of WGS 84, because that's what was
/// compared, and because it leaves out the shift between some pairs of systems when asked to convert directly.
/// </remarks>
internal sealed class Projections
{
    private const int Wgs84 = 4326;

    /// <summary>How far a point may be off after converting it back, in meters, before it counts as outside the system's area.</summary>
    private const double Tolerance = 1;

    private const double MetersPerDegree = 111_320;

    private static readonly Lazy<HashSet<int>> Tested = new(ReadCodes);

    private readonly int _from;
    private readonly int _to;
    private readonly ProjectionInfo _source;
    private readonly ProjectionInfo _target;
    private readonly ProjectionInfo _wgs84 = ProjectionInfo.FromEpsgCode(Wgs84);

    public Projections(int from, int to)
    {
        (_from, _to) = (from, to);
        (_source, _target) = (Get(from), Get(to));
    }

    /// <summary>Whether the source is longitude and latitude, rather than meters or feet on a map.</summary>
    public bool FromDegrees => _source.IsLatLon;

    /// <summary>The codes that can be used.</summary>
    internal static IReadOnlySet<int> Codes => Tested.Value;

    /// <summary>Converts points in place. Each has two numbers: longitude or easting, then latitude or northing.</summary>
    /// <returns>The first point that can't be converted, or null.</returns>
    public int? Convert(double[] points)
    {
        var count = points.Length / 2;
        if (_from == _to || count == 0)
        {
            return null;
        }

        var original = (double[])points.Clone();
        Through(points, _source, _target);
        var back = (double[])points.Clone();
        Through(back, _target, _source);
        for (var i = 0; i < count; i++)
        {
            var (east, north) = (back[2 * i] - original[2 * i], back[(2 * i) + 1] - original[(2 * i) + 1]);
            if (FromDegrees)
            {
                // 180 and -180 are the same.
                east = Math.IEEERemainder(east, 360) * Math.Cos(double.DegreesToRadians(original[(2 * i) + 1])) * MetersPerDegree;
                north *= MetersPerDegree;
            }
            else
            {
                (east, north) = (east * _source.Unit.Meters, north * _source.Unit.Meters);
            }

            // Written so that a NaN is an error too.
            if (!(Math.Abs(east) <= Tolerance && Math.Abs(north) <= Tolerance)
                || !double.IsFinite(points[2 * i]) || !double.IsFinite(points[(2 * i) + 1]))
            {
                return i;
            }
        }

        return null;
    }

    private void Through(double[] points, ProjectionInfo from, ProjectionInfo to)
    {
        var heights = new double[points.Length / 2];
        if (from != _source || _from != Wgs84)
        {
            Reproject.ReprojectPoints(points, heights, from, _wgs84, 0, heights.Length);
        }

        // The height that a shift gives isn't wanted: everything counts as being on the ground.
        Array.Clear(heights);
        Reproject.ReprojectPoints(points, heights, _wgs84, to, 0, heights.Length);
    }

    private static ProjectionInfo Get(int code) => Codes.Contains(code)
        ? ProjectionInfo.FromEpsgCode(code)
        : throw new ArgumentException(
            $"EPSG:{code} can't be used. Either there's no such coordinate system, or it couldn't be converted within 5 m when it was tested. " +
            "That includes everything based on NAD27 and most of ED50, which need data that isn't here.");

    private static HashSet<int> ReadCodes()
    {
        using var stream = typeof(Projections).Assembly.GetManifestResourceStream("epsg-codes.txt")!;
        using var reader = new StreamReader(stream);
        var codes = new HashSet<int>();
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith('#'))
            {
                continue;
            }

            foreach (var range in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var ends = range.Split('-');
                var first = int.Parse(ends[0], System.Globalization.CultureInfo.InvariantCulture);
                var last = int.Parse(ends[^1], System.Globalization.CultureInfo.InvariantCulture);
                codes.UnionWith(Enumerable.Range(first, last - first + 1));
            }
        }

        return codes;
    }
}
