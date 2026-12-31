namespace UltimateTaskEngine.Tasks;

/// <summary>Input for <see cref="GeoDistanceTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="From">The columns of the first place.</param>
/// <param name="To">The columns of the second place.</param>
/// <param name="Name">The new column's name.</param>
/// <param name="Unit">What the distance is measured in.</param>
public sealed record GeoDistanceInput(
    Table Table, GeoPoint From, GeoPoint To, string Name = "distance", DistanceUnit Unit = DistanceUnit.Meters);

/// <summary>
/// Adds the distance between two places in each row, in a straight line over the surface. The earth counts as round, so it can
/// be up to 0.5% off. It's null if one of the places is missing.
/// </summary>
[TaskType("geo.distance")]
public sealed class GeoDistanceTask : ITask<GeoDistanceInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(GeoDistanceInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Table;
        var (from, to) = (new CoordinateColumns(table, input.From), new CoordinateColumns(table, input.To));
        var meters = Earth.MetersPer(input.Unit);
        var rows = new List<IReadOnlyList<object?>>(table.Rows.Count);
        for (var i = 0; i < table.Rows.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            object? distance = from.ReadPlace(i) is { } a && to.ReadPlace(i) is { } b ? Earth.Distance(a, b) / meters : null;
            rows.Add([.. table.Rows[i], distance]);
        }

        return Task.FromResult(Table.FromChecked([.. table.Columns, new Column(input.Name, ColumnType.Double)], rows));
    }
}

/// <summary>Input for <see cref="GeoNearestTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="Places">The places to choose from.</param>
/// <param name="At">The table's columns that say where each row is. <c>latitude</c> and <c>longitude</c> if not set.</param>
/// <param name="PlacesAt">The same for <paramref name="Places"/>. The same names if not set.</param>
/// <param name="Within">How far away a place may be at most, in <paramref name="Unit"/>. Any distance if not set.</param>
/// <param name="Unit">What distances are measured in.</param>
/// <param name="DistanceName">The name of the new column with the distance.</param>
/// <param name="PlacePrefix">What to put before a place column's name if the table has a column with that name.</param>
/// <param name="OnlyMatches">Whether to leave out rows without a place. Otherwise the place's columns are null.</param>
public sealed record GeoNearestInput(
    Table Table,
    Table Places,
    GeoPoint? At = null,
    GeoPoint? PlacesAt = null,
    double? Within = null,
    DistanceUnit Unit = DistanceUnit.Meters,
    string DistanceName = "distance",
    string PlacePrefix = "nearest_",
    bool OnlyMatches = false);

/// <summary>
/// Adds the nearest row of another table to each row, with how far away it is. If two are equally near, it's the first one.
/// </summary>
[TaskType("geo.nearest")]
public sealed class GeoNearestTask : ITask<GeoNearestInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(GeoNearestInput input, TaskContext context, CancellationToken cancellationToken)
    {
        if (input.Within is { } within && !(within >= 0))
        {
            throw new ArgumentException("The largest distance can't be negative.");
        }

        var (table, places) = (input.Table, input.Places);
        var at = new CoordinateColumns(table, input.At ?? new GeoPoint());
        var placesAt = new CoordinateColumns(places, input.PlacesAt ?? input.At ?? new GeoPoint());
        var meters = Earth.MetersPer(input.Unit);
        var found = new List<(Place Place, int Row)>(places.Rows.Count);
        for (var i = 0; i < places.Rows.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (placesAt.ReadPlace(i) is { } place)
            {
                found.Add((place, i));
            }
        }

        var tree = new PlaceTree(found);
        var rows = new List<IReadOnlyList<object?>>(table.Rows.Count);
        for (var i = 0; i < table.Rows.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (at.ReadPlace(i) is { } here
                && tree.Nearest(here) is var (place, row)
                && Earth.Distance(here, place) / meters is var distance
                && distance <= (input.Within ?? double.PositiveInfinity))
            {
                rows.Add([.. table.Rows[i], .. places.Rows[row], distance]);
            }
            else if (!input.OnlyMatches)
            {
                rows.Add([.. table.Rows[i], .. new object?[places.Columns.Count + 1]]);
            }
        }

        var added = places.Columns.Select(c => table.TryIndexOf(c.Name) is null ? c : c with { Name = input.PlacePrefix + c.Name });
        return Task.FromResult(Table.FromChecked([.. table.Columns, .. added, new Column(input.DistanceName, ColumnType.Double)], rows));
    }
}

/// <summary>
/// Finds the nearest place without looking at all of them. Places are points in space on a ball, so the date line and the
/// poles need nothing special: the nearest through the earth is also the nearest over its surface.
/// </summary>
internal sealed class PlaceTree
{
    private readonly Node[] _nodes;

    public PlaceTree(IEnumerable<(Place Place, int Row)> places)
    {
        // Many rows can have the same place, and only the first counts. Without this, each search would visit all of them.
        _nodes = [.. places.DistinctBy(p => p.Place).Select(p => new Node(p.Place, p.Row, ToSpace(p.Place)))];
        Build(0, _nodes.Length, 0);
    }

    public (Place Place, int Row)? Nearest(Place place)
    {
        var best = (Distance: double.PositiveInfinity, Node: -1);
        Search(ToSpace(place), 0, _nodes.Length, 0, ref best);
        return best.Node < 0 ? null : (_nodes[best.Node].Place, _nodes[best.Node].Row);
    }

    /// <summary>Puts the middle one in the middle, the smaller ones before it and the larger ones after it, and so on inside those.</summary>
    private void Build(int start, int end, int axis)
    {
        if (end - start < 2)
        {
            return;
        }

        Array.Sort(_nodes, start, end - start, Comparer<Node>.Create((a, b) => a.Position[axis].CompareTo(b.Position[axis])));
        var middle = (start + end) / 2;
        Build(start, middle, (axis + 1) % 3);
        Build(middle + 1, end, (axis + 1) % 3);
    }

    private void Search(double[] target, int start, int end, int axis, ref (double Distance, int Node) best)
    {
        if (start >= end)
        {
            return;
        }

        var middle = (start + end) / 2;
        var node = _nodes[middle];
        var distance = 0.0;
        for (var i = 0; i < 3; i++)
        {
            distance += (target[i] - node.Position[i]) * (target[i] - node.Position[i]);
        }

        // Equal only when exactly as far, and then the first one in the table wins.
        // ReSharper disable once CompareOfFloatsByEqualityOperator
        if (distance < best.Distance || (distance == best.Distance && node.Row < _nodes[best.Node].Row))
        {
            best = (distance, middle);
        }

        var side = target[axis] - node.Position[axis];
        var next = (axis + 1) % 3;
        var (near, far) = side < 0 ? ((start, middle), (middle + 1, end)) : ((middle + 1, end), (start, middle));
        Search(target, near.Item1, near.Item2, next, ref best);
        if (side * side <= best.Distance)
        {
            Search(target, far.Item1, far.Item2, next, ref best);
        }
    }

    private static double[] ToSpace(Place place)
    {
        var (sinLatitude, cosLatitude) = Math.SinCos(double.DegreesToRadians(place.Latitude));
        var (sinLongitude, cosLongitude) = Math.SinCos(double.DegreesToRadians(place.Longitude));
        return [cosLatitude * cosLongitude, cosLatitude * sinLongitude, sinLatitude];
    }

    private sealed record Node(Place Place, int Row, double[] Position);
}
