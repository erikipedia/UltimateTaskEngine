namespace UltimateTaskEngine.Tasks;

/// <summary>Input for <see cref="GeoConvertTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="From">The EPSG code of the coordinates now, such as 4326 for GPS or 27700 for the British National Grid.</param>
/// <param name="To">The EPSG code to convert them to.</param>
/// <param name="X">The column with the longitude or easting, whatever order the system itself has.</param>
/// <param name="Y">The column with the latitude or northing.</param>
/// <param name="ToX">The column for the converted longitude or easting. If the table has it, it's replaced; otherwise it's added.</param>
/// <param name="ToY">The column for the converted latitude or northing. The same goes for it.</param>
public sealed record GeoConvertInput(Table Table, int From, int To, string X, string Y, string ToX, string ToY);

/// <summary>
/// Converts coordinates from one system to another, such as from GPS to a national grid. The result can be a few meters off
/// when the two systems are based on different measurements of the earth, so it's for maps and reports, not for surveying.
/// </summary>
[TaskType("geo.convert")]
public sealed class GeoConvertTask : ITask<GeoConvertInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(GeoConvertInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Table;
        if (string.Equals(input.ToX, input.ToY, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Column '{input.ToX}' can't be both coordinates.");
        }

        var projections = new Projections(input.From, input.To);
        var columns = new CoordinateColumns(table, input.X, input.Y, projections.FromDegrees);
        var found = new List<int>(table.Rows.Count);
        var points = new List<double>(table.Rows.Count * 2);
        for (var i = 0; i < table.Rows.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (columns.Read(i) is var (x, y))
            {
                found.Add(i);
                points.Add(x);
                points.Add(y);
            }
        }

        double[] converted = [.. points];
        if (projections.Convert(converted) is { } wrong)
        {
            throw new InvalidDataException(
                $"In row {found[wrong] + 1}, {Cell.ToText(points[2 * wrong])}, {Cell.ToText(points[(2 * wrong) + 1])} can't be converted " +
                $"from EPSG:{input.From} to EPSG:{input.To}. It's probably outside the area that one of them is for.");
        }

        var names = table.Columns.ToList();
        var (toX, toY) = (Place(input.ToX), Place(input.ToY));
        var rows = new List<IReadOnlyList<object?>>(table.Rows.Count);
        var next = 0;
        for (var i = 0; i < table.Rows.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = new object?[names.Count];
            for (var c = 0; c < table.Columns.Count; c++)
            {
                row[c] = table.Rows[i][c];
            }

            // Also when there's nothing to convert, so that an old value can't be taken for a converted one.
            (row[toX], row[toY]) = (null, null);
            if (next < found.Count && found[next] == i)
            {
                (row[toX], row[toY]) = (converted[2 * next], converted[(2 * next) + 1]);
                next++;
            }

            rows.Add(row);
        }

        return Task.FromResult(Table.FromChecked(names, rows));

        int Place(string name)
        {
            var column = new Column(name, ColumnType.Double);
            if (table.TryIndexOf(name) is { } index)
            {
                names[index] = column with { Name = names[index].Name };
                return index;
            }

            names.Add(column);
            return names.Count - 1;
        }
    }
}
