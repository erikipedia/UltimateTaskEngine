using System.Text;
using System.Xml;

namespace UltimateTaskEngine.Tasks;

/// <summary>Input for <see cref="ToKmlTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="Name">The column with the name that the map shows at each place.</param>
/// <param name="At">The columns that say where each row is. <c>latitude</c> and <c>longitude</c> if not set.</param>
/// <param name="Description">A column with a text to show for the place. Map programs may read it as HTML.</param>
/// <param name="Title">The title of the whole file.</param>
public sealed record ToKmlInput(Table Table, string Name, GeoPoint? At = null, string? Description = null, string? Title = null);

/// <summary>
/// Writes a table as KML, for Google Earth and other map programs, with a placemark per row. The other columns come along as
/// data that the program can show. Rows without coordinates are in the list but not on the map.
/// </summary>
[TaskType("geo.to-kml")]
public sealed class ToKmlTask : ITask<ToKmlInput, string>
{
    private const string Kml = "http://www.opengis.net/kml/2.2";

    /// <inheritdoc/>
    public Task<string> ExecuteAsync(ToKmlInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Table;
        var at = new CoordinateColumns(table, input.At ?? new GeoPoint());
        var name = table.IndexOf(input.Name);
        int? description = input.Description is null ? null : table.IndexOf(input.Description);
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true, NewLineChars = "\n" }))
        {
            writer.WriteStartElement("kml", Kml);
            writer.WriteStartElement("Document", Kml);
            if (input.Title is not null)
            {
                writer.WriteElementString("name", Kml, input.Title);
            }

            for (var i = 0; i < table.Rows.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var place = at.ReadPlace(i);
                try
                {
                    WritePlacemark(writer, i, place);
                }
                catch (ArgumentException exception)
                {
                    throw new InvalidDataException($"Row {i + 1} has a character that KML can't hold. {exception.Message}", exception);
                }
            }

            writer.WriteEndElement();
            writer.WriteEndElement();
        }

        return Task.FromResult(Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length));

        // The order of the elements is part of the format.
        void WritePlacemark(XmlWriter writer, int index, Place? place)
        {
            var row = table.Rows[index];
            writer.WriteStartElement("Placemark", Kml);
            writer.WriteElementString("name", Kml, Cell.ToText(row[name]));
            if (description is { } text && row[text] is { } shown)
            {
                writer.WriteElementString("description", Kml, Cell.ToText(shown));
            }

            var others = Enumerable.Range(0, table.Columns.Count).Where(c => c != name && c != description && !at.Contains(c)).ToList();
            if (others.Count > 0)
            {
                writer.WriteStartElement("ExtendedData", Kml);
                foreach (var column in others)
                {
                    writer.WriteStartElement("Data", Kml);
                    writer.WriteAttributeString("name", table.Columns[column].Name);
                    writer.WriteElementString("value", Kml, Cell.ToText(row[column]));
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
            }

            if (place is var (latitude, longitude))
            {
                writer.WriteStartElement("Point", Kml);
                writer.WriteElementString("coordinates", Kml, $"{Cell.ToText(longitude)},{Cell.ToText(latitude)}");
                writer.WriteEndElement();
            }

            writer.WriteEndElement();
        }
    }
}
