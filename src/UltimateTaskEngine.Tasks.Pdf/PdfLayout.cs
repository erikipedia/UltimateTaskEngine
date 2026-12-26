using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Writer;

namespace UltimateTaskEngine.Tasks;

/// <summary>Puts text, tables and images on pages from top to bottom. All lengths are in points, 72 to an inch.</summary>
internal sealed partial class PdfLayout : IDisposable
{
    public const double PointsPerMm = 72 / 25.4;

    private const double LineHeight = 1.25;
    private const double Padding = 3;
    private const byte LineGray = 160;
    private const byte ShadeGray = 230;
    private const long MostPixels = 50_000_000;

    private readonly PdfDocumentBuilder _builder = new();
    private readonly List<PdfPageBuilder> _pages = [];
    private readonly Dictionary<byte[], PdfPageBuilder.AddedImage> _images = new(ReferenceEqualityComparer.Instance);
    private readonly PdfFace _regular;
    private readonly PdfFace _bold;
    private readonly double _pageWidth;
    private readonly double _pageHeight;
    private readonly double _left;
    private readonly double _width;
    private readonly double _top;
    private readonly double _bottom;
    private readonly double _fontSize;
    private readonly RegionFormat _region;
    private readonly CancellationToken _cancellationToken;
    private double _y;

    /// <param name="fonts">The font files.</param>
    /// <param name="pageMm">The page's width and height in millimeters.</param>
    /// <param name="marginsMm">The margins in millimeters.</param>
    /// <param name="fontSize">The usual size of letters.</param>
    /// <param name="region">How tables write formatted values.</param>
    /// <param name="cancellationToken">Stops the work between rows.</param>
    public PdfLayout(
        PdfFonts fonts,
        (double Width, double Height) pageMm,
        (double Top, double Bottom, double Left, double Right) marginsMm,
        double fontSize,
        RegionFormat region,
        CancellationToken cancellationToken)
    {
        (_pageWidth, _pageHeight) = (pageMm.Width * PointsPerMm, pageMm.Height * PointsPerMm);
        _left = marginsMm.Left * PointsPerMm;
        _width = _pageWidth - _left - (marginsMm.Right * PointsPerMm);
        _top = _pageHeight - (marginsMm.Top * PointsPerMm);
        _bottom = marginsMm.Bottom * PointsPerMm;
        _fontSize = fontSize;
        _region = region;
        _cancellationToken = cancellationToken;
        _regular = new PdfFace(_builder, fonts.Regular, thicken: false);
        _bold = new PdfFace(_builder, fonts.Bold ?? fonts.Regular, thicken: fonts.Bold is null);
        NewPage();
    }

    public int PageCount => _pages.Count;

    private PdfPageBuilder Page => _pages[^1];

    private bool AtTop => _y >= _top;

    public void Dispose() => _builder.Dispose();

    public void NewPage()
    {
        _cancellationToken.ThrowIfCancellationRequested();
        _pages.Add(_builder.AddPage(_pageWidth, _pageHeight));
        _y = _top;
    }

    /// <summary>Adds a heading or a paragraph.</summary>
    public void AddText(PdfBlock block)
    {
        var isHeading = block.Type == PdfBlockType.Heading;
        var size = block.FontSize ?? (isHeading ? _fontSize * (block.Level ?? 1) switch { 1 => 1.6, 2 => 1.3, _ => 1.1 } : _fontSize);
        CheckSize(size);
        var face = block.Bold ?? isHeading ? _bold : _regular;
        var (color, background) = (ReadColor(block.Color), ReadColor(block.Background));
        var inset = background is null ? 0 : Padding;
        var lines = Placed(() => face.Wrap(block.Text!, size, _width - (2 * inset), Page), () => $"In the {block.Type} '{Cell.Shorten(block.Text)}'");
        var height = size * LineHeight;
        if (height > _top - _bottom)
        {
            throw new ArgumentException($"Letters of {size} points don't fit between the margins.");
        }

        if (isHeading)
        {
            if (!AtTop)
            {
                _y -= _fontSize * 0.6;
            }

            // Not alone at the bottom of a page.
            var needed = (lines.Count * height) + (3 * _fontSize * LineHeight);
            if (_y - needed < _bottom && needed <= _top - _bottom && !AtTop)
            {
                NewPage();
            }
        }

        foreach (var line in lines)
        {
            if (_y - height < _bottom)
            {
                NewPage();
            }

            if (background is { } behind)
            {
                Fill(_left, _y - height, _width, height, behind);
            }

            DrawLine(line, face, size, _left + inset, _width - (2 * inset), _y, block.Align ?? PdfAlignment.Left, color);
            _y -= height;
        }

        _y -= isHeading ? size * 0.4 : _fontSize * 0.8;
    }

    /// <summary>Adds an image, on a new page if it doesn't fit under what's there.</summary>
    public void AddImage(FileContent file, double? widthMm, PdfAlignment align)
    {
        var (pixelsWide, pixelsHigh, isPng) = ReadImageSize(file);

        // 96 pixels to an inch, the usual size on a screen.
        var width = widthMm * PointsPerMm ?? Math.Min(pixelsWide * 0.75, _width);
        if (!(width > 0) || width > _width + 0.01)
        {
            throw new ArgumentException($"An image {widthMm} mm wide doesn't fit between the margins.");
        }

        var height = width * pixelsHigh / pixelsWide;
        if (height > _top - _bottom)
        {
            (width, height) = (width * (_top - _bottom) / height, _top - _bottom);
        }

        if (_y - height < _bottom && !AtTop)
        {
            NewPage();
        }

        var x = _left + Offset(align, _width - width);
        var place = new PdfRectangle(x, _y - height, x + width, _y);
        try
        {
            if (_images.TryGetValue(file.Content, out var known))
            {
                Page.AddImage(known, place);
            }
            else
            {
                _images[file.Content] = isPng ? Page.AddPng(file.Content, place) : Page.AddJpeg(file.Content, place);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new ArgumentException($"The image '{file.FileName}' can't be read: {exception.Message}", exception);
        }

        _y -= height + (_fontSize * 0.8);
    }

    /// <summary>Adds a table. A row stays on one page unless it's taller than that.</summary>
    public void AddTable(Table table, IReadOnlyList<PdfColumn>? settings, bool totalRow, double fontSize)
    {
        if (table.Columns.Count == 0)
        {
            throw new ArgumentException("The table has no columns.");
        }

        CheckSize(fontSize);
        var columns = Columns(table, settings);
        var texts = new string[table.Rows.Count][];
        for (var i = 0; i < texts.Length; i++)
        {
            texts[i] = [.. table.Rows[i].Select((cell, c) => columns[c].Write(cell))];
        }

        var widths = Widths(columns, texts, fontSize, totalRow);
        var lineHeight = fontSize * LineHeight;
        var heading = Placed(() => columns.Select((c, i) => _bold.Wrap(c.Heading, fontSize, widths[i] - (2 * Padding), Page)).ToArray(), () => "In the table's heading");
        var headingHeight = (heading.Max(c => c.Count) * lineHeight) + Padding;
        if (headingHeight + lineHeight + Padding > _top - _bottom)
        {
            throw new ArgumentException("The table's heading leaves no room for its rows. Use fewer columns, smaller letters or a larger page.");
        }

        if (_y - headingHeight - lineHeight - Padding < _bottom)
        {
            NewPage();
        }

        var start = StartTable();
        for (var i = 0; i < texts.Length; i++)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var isTotal = totalRow && i == texts.Length - 1;
            var face = isTotal ? _bold : _regular;
            var cells = new List<string>[columns.Length];
            for (var c = 0; c < cells.Length; c++)
            {
                cells[c] = Placed(() => face.Wrap(texts[i][c], fontSize, widths[c] - (2 * Padding), Page), () => $"In row {i + 1}, column '{table.Columns[c].Name}'");
            }

            var lines = cells.Max(c => c.Count);
            for (var from = 0; from < lines;)
            {
                var room = (int)((_y - _bottom - Padding + 0.001) / lineHeight);
                var roomOnNew = (int)((_top - headingHeight - _bottom - Padding + 0.001) / lineHeight);
                if (room < 1 || (room < lines - from && room < roomOnNew))
                {
                    EndTable(start);
                    NewPage();
                    start = StartTable();
                    continue;
                }

                var count = Math.Min(room, lines - from);
                DrawRow(cells, from, count, face, shade: false);
                from += count;
            }
        }

        EndTable(start);
        _y -= _fontSize;

        double StartTable()
        {
            var top = _y;
            DrawRow(heading, 0, heading.Max(c => c.Count), _bold, shade: true);
            return top;
        }

        void EndTable(double top)
        {
            var x = _left;
            Page.SetStrokeColor(LineGray, LineGray, LineGray);
            foreach (var width in widths.Prepend(0))
            {
                x += width;
                Page.DrawLine(new PdfPoint(x, top), new PdfPoint(x, _y), 0.5);
            }

            Page.ResetColor();
        }

        void DrawRow(List<string>[] cells, int from, int count, PdfFace face, bool shade)
        {
            var height = (count * lineHeight) + Padding;
            var total = widths.Sum();
            if (shade)
            {
                Fill(_left, _y - height, total, height, (ShadeGray, ShadeGray, ShadeGray));
                Rule(_y);
            }

            var x = _left;
            for (var c = 0; c < cells.Length; c++)
            {
                for (var line = 0; line < count && from + line < cells[c].Count; line++)
                {
                    DrawLine(
                        cells[c][from + line], face, fontSize, x + Padding, widths[c] - (2 * Padding), _y - (Padding / 2) - (line * lineHeight), columns[c].Align, null);
                }

                x += widths[c];
            }

            _y -= height;
            Rule(_y);

            void Rule(double y)
            {
                Page.SetStrokeColor(LineGray, LineGray, LineGray);
                Page.DrawLine(new PdfPoint(_left, y), new PdfPoint(_left + total, y), 0.5);
                Page.SetStrokeColor(0, 0, 0);
            }
        }
    }

    /// <summary>Writes the headers and footers, now that the number of pages is known, and returns the file.</summary>
    public byte[] Finish(string title, string? header, string? footer, DateTimeOffset made)
    {
        var size = Math.Max(4, _fontSize - 1);
        var height = size * LineHeight;
        for (var i = 0; i < _pages.Count; i++)
        {
            Write(header, (_pageHeight + _top) / 2, "header");
            Write(footer, _bottom / 2, "footer");

            void Write(string? text, double middle, string what)
            {
                if (string.IsNullOrEmpty(text))
                {
                    return;
                }

                var page = _pages[i];
                var full = PageNumber().Replace(text, m => (m.Value == "{page}" ? i + 1 : _pages.Count).ToString(CultureInfo.InvariantCulture));
                var lines = Placed(() => _regular.Wrap(full, size, _width, page), () => $"In the {what}");
                for (var line = 0; line < lines.Count; line++)
                {
                    var top = middle + (lines.Count * height / 2) - (line * height);
                    var x = _left + Offset(PdfAlignment.Center, _width - _regular.Measure(lines[line], size, page));
                    _regular.Draw(lines[line], size, x, Baseline(top, size), page);
                }
            }
        }

        _builder.DocumentInformation.Title = title;
        _builder.DocumentInformation.Creator = "UltimateTaskEngine";
        _builder.DocumentInformation.CreationDate = made.UtcDateTime.ToString("'D:'yyyyMMddHHmmss'Z'", CultureInfo.InvariantCulture);
        return _builder.Build();
    }

    public static void CheckSize(double size)
    {
        if (size is not (>= 4 and <= 72))
        {
            throw new ArgumentException($"The font size must be from 4 to 72 points, not {size}.");
        }
    }

    private static double Baseline(double top, double size) => top - (size * ((LineHeight - 1) / 2)) - (size * 0.8);

    private static double Offset(PdfAlignment align, double room) => align switch
    {
        PdfAlignment.Left => 0,
        PdfAlignment.Center => room / 2,
        PdfAlignment.Right => room,
        _ => throw new ArgumentException($"Unknown alignment {align}."),
    };

    private static T Placed<T>(Func<T> make, Func<string> where)
    {
        try
        {
            return make();
        }
        catch (MissingCharacterException exception)
        {
            throw new ArgumentException($"{where()}: {exception.Message}", exception);
        }
    }

    private static (byte R, byte G, byte B)? ReadColor(string? color) => color switch
    {
        null => null,
        _ when color.Length == 7 && color[0] == '#' && uint.TryParse(color.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb) =>
            ((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb),
        _ => throw new ArgumentException($"'{color}' isn't a color. Write it as #RRGGBB, such as #C00000."),
    };

    private void DrawLine(string text, PdfFace face, double size, double x, double width, double top, PdfAlignment align, (byte R, byte G, byte B)? color)
    {
        if (text.Length == 0)
        {
            return;
        }

        if (color is var (r, g, b))
        {
            Page.SetTextAndFillColor(r, g, b);
            Page.SetStrokeColor(r, g, b);
        }

        x += align == PdfAlignment.Left ? 0 : Offset(align, width - face.Measure(text, size, Page));
        face.Draw(text, size, x, Baseline(top, size), Page);
        if (color is not null)
        {
            Page.ResetColor();
        }
    }

    private void Fill(double x, double y, double width, double height, (byte R, byte G, byte B) color)
    {
        Page.SetTextAndFillColor(color.R, color.G, color.B);
        Page.SetStrokeColor(color.R, color.G, color.B);
        Page.DrawRectangle(new PdfPoint(x, y), width, height, 0, fill: true);
        Page.ResetColor();
    }

    private ShownColumn[] Columns(Table table, IReadOnlyList<PdfColumn>? settings)
    {
        var byColumn = new Dictionary<int, PdfColumn>();
        foreach (var setting in settings ?? [])
        {
            if (!byColumn.TryAdd(table.IndexOf(setting.Name), setting))
            {
                throw new ArgumentException($"Column '{setting.Name}' has settings twice.");
            }
        }

        return [.. table.Columns.Select((column, i) => new ShownColumn(column, byColumn.GetValueOrDefault(i), _region))];
    }

    /// <summary>
    /// Shares the page's width. Columns that need less than an equal share get what they need, the wide ones share the rest,
    /// and if there's room left, all of them grow.
    /// </summary>
    private double[] Widths(ShownColumn[] columns, string[][] texts, double size, bool totalRow)
    {
        var least = size + (2 * Padding);
        var widths = columns.Select(c => c.Width ?? 0).ToArray();
        var open = Enumerable.Range(0, columns.Length).Where(i => columns[i].Width is null).ToList();
        var room = _width - widths.Sum();
        if (room < -0.01 || room < open.Count * least || Array.Exists(columns, c => c.Width < least))
        {
            throw new ArgumentException(
                $"The table's {columns.Length} columns don't fit on the page. Use landscape, smaller letters, fewer columns or other widths.");
        }

        if (open.Count == 0)
        {
            return widths;
        }

        foreach (var c in open)
        {
            var natural = Placed(() => _bold.Longest(columns[c].Heading, size, Page), () => "In the table's heading");
            for (var i = 0; i < texts.Length; i++)
            {
                var face = totalRow && i == texts.Length - 1 ? _bold : _regular;
                natural = Math.Max(natural, Placed(() => face.Longest(texts[i][c], size, Page), () => $"In row {i + 1}, column '{columns[c].Name}'"));
            }

            // A little more, so that rounding never wraps the longest value.
            widths[c] = Math.Max(least, natural + (2 * Padding) + 0.1);
        }

        var wide = open.OrderBy(c => widths[c]).ToList();
        while (wide.Count > 0 && widths[wide[0]] <= room / wide.Count)
        {
            room -= widths[wide[0]];
            wide.RemoveAt(0);
        }

        if (wide.Count > 0)
        {
            foreach (var c in wide)
            {
                widths[c] = room / wide.Count;
            }
        }
        else
        {
            var used = open.Sum(c => widths[c]);
            foreach (var c in open)
            {
                widths[c] *= (used + room) / used;
            }
        }

        return widths;
    }

    /// <summary>Reads an image's size from its first bytes, before anything is unpacked.</summary>
    private static (int Width, int Height, bool IsPng) ReadImageSize(FileContent file)
    {
        var bytes = file.Content.AsSpan();
        var (width, height, isPng) = (0, 0, false);
        if (bytes.Length > 24 && bytes[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            (width, height, isPng) = (BinaryPrimitives.ReadInt32BigEndian(bytes[16..]), BinaryPrimitives.ReadInt32BigEndian(bytes[20..]), true);
        }
        else if (bytes.Length > 4 && bytes[0] == 0xFF && bytes[1] == 0xD8)
        {
            for (var i = 2; i + 9 < bytes.Length && bytes[i] == 0xFF;)
            {
                var marker = bytes[i + 1];
                if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
                {
                    (height, width) = (BinaryPrimitives.ReadUInt16BigEndian(bytes[(i + 5)..]), BinaryPrimitives.ReadUInt16BigEndian(bytes[(i + 7)..]));
                    break;
                }

                i += marker == 0xFF ? 1 : 2 + BinaryPrimitives.ReadUInt16BigEndian(bytes[(i + 2)..]);
            }
        }

        return width <= 0 || height <= 0 ? throw new ArgumentException($"'{file.FileName}' isn't a PNG or JPEG image.")
            : (long)width * height > MostPixels ? throw new ArgumentException($"The image '{file.FileName}' is too large: {width} x {height} pixels.")
            : (width, height, isPng);
    }

    [GeneratedRegex(@"\{pages?\}")]
    private static partial Regex PageNumber();

    /// <summary>A column with its settings filled in.</summary>
    private sealed class ShownColumn
    {
        private readonly PdfColumn? _settings;
        private readonly PdfColumnFormat _format;
        private readonly RegionFormat _region;

        public ShownColumn(Column column, PdfColumn? settings, RegionFormat region)
        {
            var isNumber = column.Type is ColumnType.Integer or ColumnType.Decimal or ColumnType.Double;
            (Name, _settings, _region) = (column.Name, settings, region);
            Heading = settings?.Heading ?? column.Name;
            Width = settings?.WidthMm * PointsPerMm;
            Align = settings?.Align ?? (isNumber ? PdfAlignment.Right : PdfAlignment.Left);
            _format = settings?.Format
                ?? (settings?.Currency is not null ? PdfColumnFormat.Money : settings?.Decimals is not null ? PdfColumnFormat.Number : PdfColumnFormat.Plain);
            var isDate = column.Type is ColumnType.Date or ColumnType.DateTime;
            var problem = _format switch
            {
                _ when Width is { } width && !(width > 0) => "needs a width above 0",
                _ when settings?.Pattern is not null && (_format != PdfColumnFormat.Plain || settings.Format is not null) => "has both a pattern and another format",
                _ when settings?.Pattern is not null && !isNumber && !isDate => $"holds {column.Type}, which has no formats",
                PdfColumnFormat.Plain => settings?.Decimals is not null || settings?.Currency is not null ? "is plain, so it can't have decimals or a currency" : null,
                PdfColumnFormat.Date => !isDate ? $"holds {column.Type}, not dates" : settings?.Decimals is not null || settings?.Currency is not null ? "has dates, so it can't have decimals or a currency" : null,
                PdfColumnFormat.Number or PdfColumnFormat.Money or PdfColumnFormat.Percent => !isNumber ? $"holds {column.Type}, not numbers"
                    : settings?.Currency is not null && _format != PdfColumnFormat.Money ? "has a currency, but isn't money" : null,
                _ => $"has an unknown format {_format}",
            };
            if (problem is not null)
            {
                throw new ArgumentException($"Column '{column.Name}' {problem}.");
            }
        }

        public string Name { get; }

        public string Heading { get; }

        public double? Width { get; }

        public PdfAlignment Align { get; }

        public string Write(object? value) => value switch
        {
            null => "",
            _ when _settings?.Pattern is { } pattern => _region.Format(value, pattern),
            _ => _format switch
            {
                PdfColumnFormat.Number => _region.Number(value, _settings!.Decimals),
                PdfColumnFormat.Money => _region.Money(value, _settings!.Currency, _settings.Decimals),
                PdfColumnFormat.Percent => _region.Percent(value, _settings!.Decimals),
                PdfColumnFormat.Date => _region.Date(value),
                _ => Plain(value),
            },
        };

        /// <summary>Like CSV, but with a space between date and time.</summary>
        private static string Plain(object value) => value is DateTime time
            ? time.ToString(time.Ticks % TimeSpan.TicksPerSecond == 0 ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)
            : Cell.ToText(value);
    }
}
