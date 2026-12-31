using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

/// <summary>Makes PDFs and reads them back, to see what a reader would see.</summary>
public sealed class PdfTaskTests : IAsyncLifetime, IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ute-pdf-").FullName;
    private ServiceProvider _provider = null!;

    public Task InitializeAsync()
    {
        _provider = new ServiceCollection()
            .AddLogging()
            .AddUltimateTaskEngine(engine => engine.AddPdfTasks(o => o.FontFiles = TestFonts.Find()).AddFileTasks(_folder).AddTableTasks())
            .BuildServiceProvider();
        _provider.GetRequiredService<TaskEngine>().Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task A_long_table_runs_over_pages_with_its_heading_on_each()
    {
        var rows = Enumerable.Range(1, 150)
            .Select(i => new object?[] { (long)i, $"Kunde {i} Grüße", i * 1.25m, new DateOnly(2026, 1, 1).AddDays(i), i % 2 == 0 })
            .Append([151L, null, null, null, null]);
        var table = new Table(
            [new("id", ColumnType.Integer), new("customer"), new("total", ColumnType.Decimal), new("day", ColumnType.Date), new("paid", ColumnType.Boolean)],
            rows);

        var pdf = await Run<FileContent>("pdf.create", new PdfCreateInput(
            "orders.pdf", "Orders in January", "Made for the shop.\nSecond line.", table, Header: "Shop report"));

        Assert.Equal("orders.pdf", pdf.FileName);
        Assert.Equal("application/pdf", pdf.ContentType);
        using var document = PdfDocument.Open(pdf.Content);
        var pages = document.GetPages().Select(Words).ToList();
        Assert.True(pages.Count >= 3, $"Only {pages.Count} pages.");
        Assert.StartsWith("Shop report Orders in January Made for the shop. Second line. id customer total day paid 1 Kunde 1 Grüße 1.25 2026-01-02 false", pages[0]);
        for (var i = 0; i < pages.Count; i++)
        {
            Assert.EndsWith($"Page {i + 1} of {pages.Count}", pages[i]);
            Assert.Contains("id customer total day paid", pages[i]);
            Assert.StartsWith("Shop report", pages[i]);
        }

        var all = string.Join(' ', pages);
        Assert.Contains("150 Kunde 150 Grüße 187.50 2026-05-31 true 151", all);
        Assert.Equal(1, CountOf(all, "Kunde 99 Grüße"));
        Assert.Equal("Orders in January", document.Information.Title);
    }

    [Fact]
    public async Task Json_pipeline_makes_a_pdf_and_saves_it()
    {
        var definition = PipelineJson.Parse($$"""
            {
              "name": "report",
              "steps": [
                { "id": "table", "task": "table.from-csv", "input": { "fields": {
                    "text": { "value": "shop,total\nNorth,0.30\nSouth,12\n" },
                    "columns": { "value": [{ "name": "total", "type": "decimal" }] } } } },
                { "id": "report", "task": "pdf.create", "input": { "fields": {
                    "fileName": { "value": "sales.pdf" },
                    "title": { "value": "Sales per shop" },
                    "table": { "from": "table" },
                    "orientation": { "value": "landscape" },
                    "footer": { "value": "Page {page} of {pages}" } } } },
                { "id": "write", "task": "file.write", "input": { "fields": {
                    "path": { "value": {{JsonSerializer.Serialize(_folder + Path.DirectorySeparatorChar)}} },
                    "file": { "from": "report" } } } }
              ],
              "output": "write"
            }
            """);
        var engine = _provider.GetRequiredService<TaskEngine>();

        var result = await engine.Submit(engine.CreatePipeline(definition)).Completion.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(Path.Combine(_folder, "sales.pdf"), result.GetOutput<string>());
        using var document = PdfDocument.Open(await File.ReadAllBytesAsync(result.GetOutput<string>()));
        var page = Assert.Single(document.GetPages());
        Assert.True(page.Width > page.Height);
        Assert.Equal("Sales per shop shop total North 0.30 South 12 Page 1 of 1", Words(page));
    }

    [Theory]
    [InlineData(PdfPageSize.A4, PdfOrientation.Portrait, 595, 842)]
    [InlineData(PdfPageSize.A4, PdfOrientation.Landscape, 842, 595)]
    [InlineData(PdfPageSize.Letter, PdfOrientation.Portrait, 612, 792)]
    [InlineData(PdfPageSize.Legal, PdfOrientation.Landscape, 1008, 612)]
    public async Task Pages_have_the_size_asked_for(PdfPageSize size, PdfOrientation orientation, double width, double height)
    {
        var pdf = await Run<FileContent>("pdf.create", new PdfCreateInput(Title: "x", PageSize: size, Orientation: orientation));

        using var document = PdfDocument.Open(pdf.Content);
        var page = Assert.Single(document.GetPages());
        Assert.Equal(width, page.Width, 0);
        Assert.Equal(height, page.Height, 0);
        Assert.Equal("x Page 1 of 1", Words(page));
    }

    [Fact]
    public async Task Text_alone_and_no_footer_work()
    {
        var pdf = await Run<FileContent>("pdf.create", new PdfCreateInput(Text: "Only text", Footer: null, Header: "{page}/{pages} {other}"));

        using var document = PdfDocument.Open(pdf.Content);
        Assert.Equal("1/1 {other} Only text", Words(Assert.Single(document.GetPages())));
        Assert.Equal("report", document.Information.Title);
    }

    [Theory]
    [InlineData(null, null, false, "report.pdf", 20.0, 10.0, "nothing to put")]
    [InlineData("x", null, false, "report.txt", 20.0, 10.0, "doesn't end with .pdf")]
    [InlineData("x", null, false, "../report.pdf", 20.0, 10.0, "isn't a file name")]
    [InlineData("x", null, false, "report.pdf", -1.0, 10.0, "don't fit")]
    [InlineData("x", null, false, "report.pdf", 96.0, 10.0, "don't fit")]
    [InlineData("x", null, false, "report.pdf", 20.0, 3.0, "from 4 to 72")]
    [InlineData(null, null, true, "report.pdf", 20.0, 10.0, "no columns")]
    public async Task Mistakes_are_explained(string? title, string? text, bool emptyTable, string fileName, double margin, double fontSize, string expected)
    {
        var input = new PdfCreateInput(fileName, title, text, emptyTable ? new Table([], []) : null, MarginMm: margin, FontSize: fontSize);

        var result = await _provider.GetRequiredService<TaskEngine>().Submit("pdf.create", input).Completion.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(TaskRunState.Failed, result.State);
        Assert.Contains(expected, result.Error!.Message);
    }

    [Fact]
    public async Task Files_are_written_whole_and_not_replaced_unless_asked()
    {
        var file = new FileContent("a.pdf", [1, 2, 3, 0, 255]);

        var path = await Run<string>("file.write", new WriteFileInput(_folder + Path.DirectorySeparatorChar, file));
        Assert.Equal(Path.Combine(_folder, "a.pdf"), path);
        Assert.Equal(file.Content, await File.ReadAllBytesAsync(path));

        Assert.IsAssignableFrom<IOException>(await Error("file.write", new WriteFileInput(path, file with { })));
        Assert.Contains("Append", (await Error("file.write", new WriteFileInput(path, file, IfFileExists.Append))).Message);
        await Run<string>("file.write", new WriteFileInput(path, new FileContent("b.pdf", [9]), IfFileExists.Replace));
        Assert.Equal([9], await File.ReadAllBytesAsync(path));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(_folder)));
    }

    [Fact]
    public void Files_survive_json_and_check_their_names()
    {
        var file = new FileContent("a.pdf", [1, 2, 0, 255]);

        var copy = JsonSerializer.Deserialize<FileContent>(JsonSerializer.Serialize(file))!;

        Assert.Equal(file.FileName, copy.FileName);
        Assert.Equal(file.Content, copy.Content);
        Assert.Equal("text/csv", new FileContent("a.CSV", []).ContentType);
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", new FileContent("a.xlsx", []).ContentType);
        Assert.Equal("image/jpeg", new FileContent("a.JPG", []).ContentType);
        Assert.Equal("application/octet-stream", new FileContent("a", []).ContentType);
        foreach (var bad in new[] { "", " ", "a/b.pdf", @"a\b.pdf", "..", "." })
        {
            Assert.Throws<ArgumentException>(() => new FileContent(bad, []));
        }

        Assert.Throws<ArgumentNullException>(() => new FileContent("a.pdf", null!));
    }

    [Fact]
    public async Task Without_a_bold_file_the_letters_are_thickened_and_bad_files_are_refused()
    {
        var regular = TestFonts.Find()?.Regular ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf");
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddUltimateTaskEngine(engine => engine.AddPdfTasks(o => o.FontFiles = new PdfFontFiles(regular)))
            .BuildServiceProvider();
        var engine = provider.GetRequiredService<TaskEngine>();
        engine.Start();
        var result = await engine.Submit("pdf.create", new PdfCreateInput(Title: "Heavy", Text: "Light")).Completion.WaitAsync(TimeSpan.FromSeconds(30));
        var pdf = result.GetOutput<FileContent>();

        using var document = PdfDocument.Open(pdf.Content);
        var letters = document.GetPage(1).Letters;
        Assert.Equal(TextRenderingMode.FillThenStroke, letters.First(l => l.Value == "H").RenderingMode);
        Assert.Equal(TextRenderingMode.Fill, letters.First(l => l.Value == "L").RenderingMode);

        var bad = Path.Combine(_folder, "bad.ttf");
        await File.WriteAllTextAsync(bad, "no font");
        Assert.Contains("bad.ttf", Assert.Throws<InvalidOperationException>(() => new PdfFonts(new PdfOptions { FontFiles = new PdfFontFiles(bad) }).Regular).Message);
    }

    [Fact]
    public async Task Blocks_come_from_a_template()
    {
        var orders = new Table(
            [new("shop"), new("day", ColumnType.Date), new("total", ColumnType.Decimal)],
            [["North \"1\"", new DateOnly(2026, 3, 1), 1200.5m], ["South", new DateOnly(2026, 3, 2), 7m], ["North \"1\"", new DateOnly(2026, 3, 3), 3m]]);
        const string template = """
            [
            {% for shop in shops %}
              { "type": "heading", "level": 2, "text": {{ shop.shop | json }} },
              { "type": "table", "table": {{ orders | where: "shop", shop.shop | table }},
                "columns": [{ "name": "total", "heading": "Total", "format": "money", "currency": "€" }, { "name": "day", "format": "date" }] },
            {% endfor %}
            ]
            """;
        var shops = new Table([new("shop")], [["North \"1\""], ["South"]]);
        var json = await Run<string>("text.template", new TextTemplateInput(
            template, Format: TemplateFormat.Json, Tables: new Dictionary<string, Table> { ["shops"] = shops, ["orders"] = orders }));

        var pdf = await Run<FileContent>("pdf.create", new PdfCreateInput(BlocksJson: json, Region: "de-DE", Footer: null));

        using var document = PdfDocument.Open(pdf.Content);
        Assert.Equal(
            "North \"1\" shop day Total North \"1\" 01.03.2026 1.200,50 € North \"1\" 03.03.2026 3,00 € South shop day Total South 02.03.2026 7,00 €",
            Words(Assert.Single(document.GetPages())));
    }

    [Fact]
    public async Task Columns_have_headings_widths_alignment_and_formats()
    {
        var table = new Table(
            [new("n", ColumnType.Decimal), new("share", ColumnType.Double), new("at", ColumnType.DateTime), new("name")],
            [[1234.5m, 0.125, new DateTime(2026, 3, 1, 14, 5, 0), "a"], [null, null, null, null]]);

        var pdf = await Run<FileContent>("pdf.create", new PdfCreateInput(
            Table: table,
            Region: "en-US",
            Footer: null,
            Columns:
            [
                new("n", "Net amount", WidthMm: 50, Align: PdfAlignment.Left, Decimals: 2),
                new("SHARE", Format: PdfColumnFormat.Percent),
                new("at", Pattern: "MMM d, HH:mm"),
                new("name", WidthMm: 30, Align: PdfAlignment.Right),
            ]));

        using var document = PdfDocument.Open(pdf.Content);
        var words = document.GetPage(1).GetWords().ToList();
        Assert.Equal("Net amount share at name 1,234.50 12.5% Mar 1, 14:05 a", string.Join(' ', words.Select(w => w.Text)));
        Assert.Equal(Mm(20) + 3, words.First(w => w.Text == "Net").BoundingBox.Left, 0);
        Assert.Equal(Mm(190) - 3, words.First(w => w.Text == "a").BoundingBox.Right, 0);
        Assert.Equal(Mm(190) - 3, words.First(w => w.Text == "name").BoundingBox.Right, 0);
        Assert.True(words.First(w => w.Text == "share").BoundingBox.Left > Mm(70));
    }

    [Fact]
    public async Task A_total_row_and_headings_are_bold_and_the_rest_is_not()
    {
        var table = new Table([new("shop"), new("sum", ColumnType.Integer)], [["North", 1L], ["South", 2L], ["Total", 3L]]);

        var pdf = await Run<FileContent>("pdf.create", new PdfCreateInput(Table: table, TotalRow: true, Footer: null));

        using var document = PdfDocument.Open(pdf.Content);
        var bold = document.GetPage(1).GetWords().Where(w => w.FontName!.Contains("Bold", StringComparison.OrdinalIgnoreCase)).Select(w => w.Text);
        Assert.Equal(["shop", "sum", "Total", "3"], bold);
    }

    [Fact]
    public async Task Margins_can_differ_per_side()
    {
        var pdf = await Run<FileContent>("pdf.create", new PdfCreateInput(
            Text: string.Join('\n', Enumerable.Repeat("Hello", 200)), Footer: null, Margins: new PdfMargins(Top: 60, Left: 5, Bottom: 90)));

        using var document = PdfDocument.Open(pdf.Content);
        Assert.True(document.NumberOfPages > 1);
        foreach (var page in document.GetPages())
        {
            var words = page.GetWords().ToList();
            Assert.Equal(Mm(5), words[0].BoundingBox.Left, 0);
            Assert.InRange(words[0].BoundingBox.Top, page.Height - Mm(60) - 6, page.Height - Mm(60));
            Assert.All(words, w => Assert.True(w.BoundingBox.Bottom >= Mm(90)));
        }
    }

    [Fact]
    public async Task Text_wraps_inside_the_margins_and_loses_nothing()
    {
        var words = string.Join(' ', Enumerable.Range(1, 300).Select(i => $"word{i}"));
        var endless = new string('x', 500);

        var pdf = await Run<FileContent>("pdf.create", new PdfCreateInput(Footer: null, Blocks:
        [
            new(PdfBlockType.Paragraph, words),
            new(PdfBlockType.Paragraph, "    indented\tand more", Background: "#FFEECC", Color: "#C00000"),
            new(PdfBlockType.Paragraph, endless, Align: PdfAlignment.Right, FontSize: 14),
        ]));

        using var document = PdfDocument.Open(pdf.Content);
        var page = Assert.Single(document.GetPages());
        Assert.StartsWith(words + " indented and more x", Words(page));
        Assert.Equal(500, page.Letters.Count(l => l.Value == "x"));
        Assert.All(page.Letters.Where(l => l.Value != " "), l => Assert.InRange(l.EndBaseLine.X, Mm(20), Mm(190) + 0.1));
        Assert.Equal(Mm(190), page.Letters.Where(l => l.Value == "x").Max(l => l.EndBaseLine.X), 0);
    }

    [Fact]
    public async Task A_row_taller_than_a_page_goes_on_and_a_shorter_one_stays_whole()
    {
        var tall = string.Join('\n', Enumerable.Range(1, 150).Select(i => $"L{i}"));
        var medium = string.Join('\n', Enumerable.Range(1, 30).Select(i => $"M{i}"));
        var table = new Table([new("a"), new("b")], [["first", medium], ["second", medium.Replace('M', 'N')], ["third", tall]]);

        var pdf = await Run<FileContent>("pdf.create", new PdfCreateInput(Table: table, Footer: null));

        using var document = PdfDocument.Open(pdf.Content);
        var pages = document.GetPages().Select(p => p.GetWords().Select(w => w.Text).ToList()).ToList();
        Assert.All(pages, p => Assert.Equal(["a", "b"], p.Take(2)));
        Assert.Contains(pages, p => p.Contains("N1") && p.Contains("N30"));
        Assert.Equal(Enumerable.Range(1, 150).Select(i => $"L{i}"), pages.SelectMany(p => p).Where(w => w[0] == 'L'));
    }

    [Fact]
    public async Task More_than_255_different_characters_fit_in_one_document()
    {
        // Latin, Greek and Cyrillic letters, which the usual fonts have.
        var text = string.Concat(Enumerable.Range(0xC0, 0x17E - 0xC0).Concat(Enumerable.Range(0x3B1, 24)).Concat(Enumerable.Range(0x410, 64)).Select(c => (char)c))
            .Normalize();

        var pdf = await Run<FileContent>("pdf.create", new PdfCreateInput(Text: text + "\ncafe\u0301", Footer: null));

        using var document = PdfDocument.Open(pdf.Content);
        Assert.True(text.Distinct().Count() > 255);
        Assert.Equal(text + "café", string.Concat(document.GetPage(1).Letters.Select(l => l.Value)));
    }

    [Fact]
    public async Task Images_keep_their_shape_and_are_stored_once()
    {
        var png = new FileContent("logo.png", Png(200, 100));
        var jpeg = new FileContent("photo.jpg", [0xFF, 0xD8, 0xFF, 0xC0, 0, 17, 8, 0, 40, 0, 80, 3, 1, 0x11, 0, 2, 0x11, 1, 3, 0x11, 1, 0xFF, 0xD9]);

        var pdf = await Run<FileContent>("pdf.create", new PdfCreateInput(
            Footer: null,
            Images: new Dictionary<string, FileContent> { ["logo"] = png },
            Blocks:
            [
                new(PdfBlockType.Image, ImageName: "Logo", WidthMm: 40),
                new(PdfBlockType.Image, Image: jpeg, Align: PdfAlignment.Right),
                new(PdfBlockType.PageBreak),
                new(PdfBlockType.Image, ImageName: "logo", Align: PdfAlignment.Center),
            ]));

        using var document = PdfDocument.Open(pdf.Content);
        var images = document.GetPages().Select(p => p.GetImages().ToList()).ToList();
        Assert.Equal([2, 1], images.Select(i => i.Count));
        Assert.Equal((Mm(40), Mm(20)), (images[0][0].BoundingBox.Width, images[0][0].BoundingBox.Height), Near);
        Assert.Equal((60d, 30d), (images[0][1].BoundingBox.Width, images[0][1].BoundingBox.Height), Near);
        Assert.Equal(Mm(190), images[0][1].BoundingBox.Right, 1);
        Assert.Equal((150d, 75d), (images[1][0].BoundingBox.Width, images[1][0].BoundingBox.Height), Near);
        Assert.Equal(1, CountOf(System.Text.Encoding.Latin1.GetString(pdf.Content), "/Width 200"));
    }

    [Fact]
    public async Task A_heading_stays_with_what_follows()
    {
        foreach (var lines in Enumerable.Range(45, 15))
        {
            var pdf = await Run<FileContent>("pdf.create", new PdfCreateInput(Footer: null, Blocks:
            [
                new(PdfBlockType.Paragraph, string.Join('\n', Enumerable.Repeat("x", lines))),
                new(PdfBlockType.Heading, "Chapter"),
                new(PdfBlockType.Table, Table: new Table([new("col")], [["cell"]])),
            ]));

            using var document = PdfDocument.Open(pdf.Content);
            var page = Assert.Single(document.GetPages(), p => Words(p).Contains("Chapter", StringComparison.Ordinal));
            Assert.EndsWith("Chapter col cell", Words(page));
        }
    }

    [Theory]
    [InlineData("""{ "type": "heading" }""", "In block 2: A Heading needs 'text'")]
    [InlineData("""{ "type": "heading", "text": "x", "level": 4 }""", "from 1 to 3")]
    [InlineData("""{ "type": "paragraph", "text": "x", "widthMm": 4 }""", "can't have 'widthMm'")]
    [InlineData("""{ "type": "paragraph", "text": "x", "color": "red" }""", "isn't a color")]
    [InlineData("""{ "type": "paragraph", "text": "x", "colour": "red" }""", "can't be read")]
    [InlineData("""{ "type": "video" }""", "can't be read")]
    [InlineData("""{ "type": 1, "text": "x" }""", "can't be read")]
    [InlineData("null", "without null")]
    [InlineData("""{ "type": "paragraph", "text": "a \uD83D\uDE00" }""", "emoji")]
    [InlineData("""{ "type": "table" }""", "either 'table' or 'tableName'")]
    [InlineData("""{ "type": "table", "tableName": "u" }""", "no table named 'u'")]
    [InlineData("""{ "type": "table", "tableName": "t", "columns": [{ "name": "zip" }] }""", "zip")]
    [InlineData("""{ "type": "table", "tableName": "t", "columns": [{ "name": "n" }, { "name": "N" }] }""", "settings twice")]
    [InlineData("""{ "type": "table", "tableName": "t", "columns": [{ "name": "s", "format": "number" }] }""", "holds Text, not numbers")]
    [InlineData("""{ "type": "table", "tableName": "t", "columns": [{ "name": "n", "format": "date" }] }""", "not dates")]
    [InlineData("""{ "type": "table", "tableName": "t", "columns": [{ "name": "n", "format": "money" }] }""", "Give a currency")]
    [InlineData("""{ "type": "table", "tableName": "t", "columns": [{ "name": "n", "format": "percent", "currency": "€" }] }""", "isn't money")]
    [InlineData("""{ "type": "table", "tableName": "t", "columns": [{ "name": "n", "format": "number", "pattern": "0" }] }""", "both a pattern")]
    [InlineData("""{ "type": "table", "tableName": "t", "columns": [{ "name": "n", "widthMm": 500 }] }""", "don't fit")]
    [InlineData("""{ "type": "image", "imageName": "text" }""", "isn't a PNG or JPEG")]
    [InlineData("""{ "type": "image", "imageName": "huge" }""", "too large")]
    [InlineData("""{ "type": "image", "imageName": "broken" }""", "'broken.png' can't be read")]
    public async Task Mistakes_in_blocks_are_explained(string block, string expected)
    {
        var broken = Png(20, 20);
        broken.AsSpan(40).Clear();
        var input = new PdfCreateInput(
            Title: "Report",
            BlocksJson: $$"""[{ "type": "paragraph", "text": "ok" }, {{block}}]""",
            Tables: new Dictionary<string, Table> { ["t"] = new Table([new("n", ColumnType.Integer), new("s")], [[1L, "x"]]) },
            Images: new Dictionary<string, FileContent>
            {
                ["text"] = new("a.png", [1, 2, 3]),
                ["huge"] = new("huge.png", [.. Png(1, 1).AsSpan(0, 16), 0, 1, 0, 0, 0, 1, 0, 0, 8]),
                ["broken"] = new("broken.png", broken),
            });

        Assert.Contains(expected, (await Error("pdf.create", input)).Message);
    }

    [Fact]
    public async Task A_character_the_font_lacks_is_reported_with_its_row()
    {
        var table = new Table([new("id", ColumnType.Integer), new("name")], [[1L, "ok"], [2L, "bad \uE123"]]);

        Assert.Contains("In row 2, column 'name': The font has no character", (await Error("pdf.create", new PdfCreateInput(Table: table))).Message);
        Assert.Contains("U+E123", (await Error("pdf.create", new PdfCreateInput(Table: table))).Message);
        Assert.Contains("In the footer", (await Error("pdf.create", new PdfCreateInput(Text: "x", Footer: "\uE123"))).Message);
    }

    [Fact]
    public async Task Settings_that_would_be_ignored_are_refused()
    {
        Assert.Contains("missing", (await Error("pdf.create", new PdfCreateInput(Text: "x", TotalRow: true))).Message);
        Assert.Contains("either blocks", (await Error("pdf.create", new PdfCreateInput(Blocks: [], BlocksJson: "[]"))).Message);
        Assert.Contains("don't fit", (await Error("pdf.create", new PdfCreateInput(Text: "x", Margins: new(Left: 150, Right: 50)))).Message);
        var wide = new Table(Enumerable.Range(1, 60).Select(i => new Column($"c{i}")), []);
        Assert.Contains("60 columns don't fit", (await Error("pdf.create", new PdfCreateInput(Table: wide))).Message);
    }

    [Fact]
    public async Task A_large_table_takes_seconds()
    {
        var table = new Table(
            [new("id", ColumnType.Integer), new("customer"), new("total", ColumnType.Decimal)],
            Enumerable.Range(1, 20_000).Select(i => new object?[] { (long)i, $"Customer {i}", i * 1.25m }));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var pdf = await Run<FileContent>("pdf.create", new PdfCreateInput(Table: table));

        // About a second here. The library before this one took most of a minute.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"Took {watch.Elapsed}.");
        using var document = PdfDocument.Open(pdf.Content);
        Assert.True(document.NumberOfPages > 300);
        Assert.Contains("20000 Customer 20000 25000.00", Words(document.GetPage(document.NumberOfPages)));
    }

    [Fact]
    public void Settings_are_checked_when_registering() =>
        new ServiceCollection().AddUltimateTaskEngine(engine =>
        {
            Assert.Throws<ArgumentException>(() => engine.AddPdfTasks(o => o.FontFamily = " "));
            Assert.Throws<ArgumentException>(() => engine.AddPdfTasks(o => o.FontFiles = new PdfFontFiles("")));
        });

    private static double Mm(double length) => length * 72 / 25.4;

    private static bool Near((double, double) a, (double, double) b) => Math.Abs(a.Item1 - b.Item1) < 0.1 && Math.Abs(a.Item2 - b.Item2) < 0.1;

    /// <summary>An image in one color.</summary>
    private static byte[] Png(int width, int height)
    {
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        (header[8], header[9]) = (8, 2);
        Chunk("IHDR", header);
        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (var y = 0; y < height; y++)
            {
                zlib.WriteByte(0);
                for (var x = 0; x < width; x++)
                {
                    zlib.Write([0x20, 0x60, 0xC0]);
                }
            }
        }

        Chunk("IDAT", packed.ToArray());
        Chunk("IEND", []);
        return png.ToArray();

        void Chunk(string name, byte[] data)
        {
            Span<byte> number = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
            png.Write(number);
            byte[] body = [.. System.Text.Encoding.ASCII.GetBytes(name), .. data];
            png.Write(body);
            var crc = 0xFFFFFFFFu;
            foreach (var part in body)
            {
                crc ^= part;
                for (var bit = 0; bit < 8; bit++)
                {
                    crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1)));
                }
            }

            BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
            png.Write(number);
        }
    }

    private static string Words(UglyToad.PdfPig.Content.Page page) => string.Join(' ', page.GetWords().Select(w => w.Text));

    private static int CountOf(string text, string part) => (text.Length - text.Replace(part, "", StringComparison.Ordinal).Length) / part.Length;

    private async Task<T> Run<T>(string type, object input) =>
        (await _provider.GetRequiredService<TaskEngine>().Submit(type, input).Completion.WaitAsync(TimeSpan.FromSeconds(60))).GetOutput<T>();

    private async Task<Exception> Error(string type, object input)
    {
        var result = await _provider.GetRequiredService<TaskEngine>().Submit(type, input).Completion.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(TaskRunState.Failed, result.State);
        return result.Error!;
    }
}
