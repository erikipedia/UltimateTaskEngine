using System.Text;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

public sealed class TextAndFileTaskTests : TaskRunner, IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ute-tests-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // --- csv

    [Theory]
    [InlineData("a,b\n1,2", "1|2")]
    [InlineData("a,b\r\n1,2\r\n", "1|2")]
    [InlineData("a,b\r1,2\r", "1|2")]
    [InlineData("\uFEFFa,b\n1,2\n\n\n", "1|2")]
    [InlineData("a,b\n,\"\"", "NULL|")]
    [InlineData("a,b\n\"x,\"\"y\"\"\r\nz\",2", "x,\"y\"\r\nz|2")]
    [InlineData("a,b\n5\" pipe, x ", "5\" pipe| x ")]
    [InlineData("a,b\n1,", "1|NULL")]
    public async Task Csv_is_read_by_the_rules(string text, string expected)
    {
        var table = await Run<Table>("table.from-csv", new FromCsvInput(text));

        Assert.Equal(["a", "b"], table.Columns.Select(c => c.Name));
        Assert.Equal(expected, string.Join('|', Assert.Single(table.Rows).Select(c => c ?? "NULL")));
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("a,\n1,2", "Column 2 has no name")]
    [InlineData("a,A\n1,2", "More than one column")]
    [InlineData("a,b\n\"x\ny\",2\n3", "line 4 has 1 fields")]
    [InlineData("a,b\n1,2,3", "line 2 has 3 fields")]
    [InlineData("a,b\n\"1,2", "opens on line 2")]
    [InlineData("a,b\n\"1\"x,2", "after a closing quote")]
    public async Task Broken_csv_is_an_error(string text, string expected) =>
        Assert.Contains(expected, (await RunToError("table.from-csv", new FromCsvInput(text))).Message);

    [Fact]
    public async Task Csv_columns_can_have_types_and_other_delimiters()
    {
        var table = await Run<Table>("table.from-csv", new FromCsvInput("x;1,5\ny;", Delimiter: ";", HasHeader: false));
        Assert.Equal(["Column1,Column2", "x,1,5", "y,NULL"], Lines(table));

        var typed = await Run<Table>("table.from-csv", new FromCsvInput("id,name\n7,007", [new Column("ID", ColumnType.Integer)]));
        Assert.Equal([7L, "007"], typed.Rows[0]);

        Assert.Contains("line 3, column 'id'", (await RunToError("table.from-csv", new FromCsvInput(
            "id,name\n7,a\nx,b", [new Column("id", ColumnType.Integer)]))).Message);
        Assert.Contains("'nope'", (await RunToError("table.from-csv", new FromCsvInput("id\n7", [new Column("nope")]))).Message);
        Assert.Contains("one character", (await RunToError("table.from-csv", new FromCsvInput("id\n7", Delimiter: "||"))).Message);
    }

    [Fact]
    public async Task Csv_round_trip_changes_nothing()
    {
        Column[] columns = [.. Enum.GetValues<ColumnType>().Select(t => new Column($"{t}, \"quoted\"", t))];
        var table = new Table(
            columns,
            [
                ["a,\"b\"\r\nc", 1L, 1.50m, 0.1, true, new DateOnly(2026, 1, 2), new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1)],
                ["", null, null, double.NaN, null, null, new DateTime(2026, 1, 2)],
                [null, null, null, null, null, null, null],
                ["\uFEFF", null, null, null, null, null, null],
            ]);

        var text = await Run<string>("table.to-csv", new ToCsvInput(table));
        var copy = await Run<Table>("table.from-csv", new FromCsvInput(text, columns));

        Assert.Equal(table.Columns, copy.Columns);
        Assert.Equal(table.Rows, copy.Rows);
    }

    [Fact]
    public async Task Csv_with_one_column_keeps_its_nulls()
    {
        var table = NewTable("a", ["x"], [null], [""]);

        var text = await Run<string>("table.to-csv", new ToCsvInput(table));

        Assert.Equal("a\r\nx\r\n\r\n\"\"\r\n", text);
        Assert.Equal(table.Rows, (await Run<Table>("table.from-csv", new FromCsvInput(text))).Rows);
    }

    // --- template

    [Fact]
    public async Task Template_repeats_rows_and_fills_in_values()
    {
        var input = new TextTemplateInput(
            "Dear {{ Name }},\n{% for row in rows %}- {{row.item}}: {{row.price}} {{currency}}\n{% endfor %}Bye",
            NewTable("item price:Decimal", ["<tea>", 1.50m], ["milk", null]),
            new Dictionary<string, object?> { ["name"] = "{{item}}", ["currency"] = "EUR" });

        Assert.Equal("Dear {{item}},\n- <tea>: 1.50 EUR\n- milk:  EUR\nBye", await Run<string>("text.template", input));
        Assert.Contains("- &lt;tea&gt;:", await Run<string>("text.template", input with { Format = TemplateFormat.Html }));
    }

    [Theory]
    [InlineData("{{oops}}", "'oops'")]
    [InlineData("{{#rows}}x{{/rows}}", "Write {% for row in rows %}")]
    [InlineData("{% for row in rows %}{% endfor %}", "no table")]
    public async Task Template_mistakes_are_explained(string template, string expected) =>
        Assert.Contains(expected, (await RunToError("text.template", new TextTemplateInput(template))).Message);

    // --- files

    [Fact]
    public async Task Existing_file_is_only_touched_when_asked()
    {
        var path = Path.Combine(_folder, "a.txt");
        var input = new WriteTextInput(path, "Grüße\n");

        Assert.Equal(path, await Run<string>("file.write-text", input));
        Assert.Equal(Encoding.UTF8.GetBytes("Grüße\n"), await File.ReadAllBytesAsync(path));

        Assert.IsAssignableFrom<IOException>(await RunToError("file.write-text", input with { Text = "other" }));
        Assert.Equal("Grüße\n", await Run<string>("file.read-text", new ReadTextInput(path)));

        await Run<string>("file.write-text", input with { Text = "more", IfExists = IfFileExists.Append });
        Assert.Equal("Grüße\nmore", await Run<string>("file.read-text", new ReadTextInput(path)));

        await Run<string>("file.write-text", input with { Text = "new", IfExists = IfFileExists.Replace });
        Assert.Equal("new", await Run<string>("file.read-text", new ReadTextInput(path)));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(_folder)));
    }

    [Fact]
    public async Task Failed_write_leaves_the_old_file_and_no_trace()
    {
        var path = Path.Combine(_folder, "a.txt");
        await File.WriteAllTextAsync(path, "old");

        // The emoji doesn't exist in this encoding, so writing fails.
        await RunToError("file.write-text", new WriteTextInput(path, new string('x', 100_000) + "😀", IfFileExists.Replace, "iso-8859-1"));

        Assert.Equal("old", await File.ReadAllTextAsync(path));
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task Invalid_text_is_an_error_not_question_marks()
    {
        var path = Path.Combine(_folder, "latin.txt");
        await File.WriteAllBytesAsync(path, Encoding.Latin1.GetBytes("Grüße"));

        Assert.IsType<DecoderFallbackException>(await RunToError("file.read-text", new ReadTextInput(path)));
        Assert.Equal("Grüße", await Run<string>("file.read-text", new ReadTextInput(path, "iso-8859-1")));
        Assert.IsType<FileNotFoundException>(await RunToError("file.read-text", new ReadTextInput(path + ".missing")));
    }

    [Fact]
    public async Task Text_can_be_stored_for_excel_and_older_windows_programs()
    {
        var path = Path.Combine(_folder, "a.csv");
        var input = new WriteTextInput(path, "Grüße €", IfFileExists.Replace, "UTF-8-BOM");

        await Run<string>("file.write-text", input);
        Assert.Equal([0xEF, 0xBB, 0xBF, .. "Grüße €"u8], await File.ReadAllBytesAsync(path));
        Assert.Equal("Grüße €", await Run<string>("file.read-text", new ReadTextInput(path)));
        await Run<string>("file.write-text", input with { Text = "!", IfExists = IfFileExists.Append });
        Assert.Equal([0xEF, 0xBB, 0xBF, .. "Grüße €!"u8], await File.ReadAllBytesAsync(path));

        await Run<string>("file.write-text", input with { Encoding = "windows-1252" });
        Assert.Equal([0x47, 0x72, 0xFC, 0xDF, 0x65, 0x20, 0x80], await File.ReadAllBytesAsync(path));
        Assert.Equal("Grüße €", await Run<string>("file.read-text", new ReadTextInput(path, "windows-1252")));
        await RunToError("file.write-text", input with { Text = "日本", Encoding = "windows-1252" });
        Assert.Contains("'nope'", (await RunToError("file.read-text", new ReadTextInput(path, "nope"))).Message);
    }

    [Fact]
    public void Bytes_for_a_file_start_with_the_mark_only_if_the_encoding_has_one()
    {
        Assert.Equal([0xEF, 0xBB, 0xBF, 0x61], TextEncoding.GetBytes("a", TextEncoding.Get("utf-8-bom")));
        Assert.Equal([0x61], TextEncoding.GetBytes("a", TextEncoding.Get("utf-8")));
        Assert.Equal([0xFF, 0xFE, 0x61, 0], TextEncoding.GetBytes("a", TextEncoding.Get("utf-16")));
    }

    // --- all together

    [Fact]
    public async Task Json_pipeline_goes_from_file_to_file()
    {
        var (source, target) = (Path.Combine(_folder, "in.csv"), Path.Combine(_folder, "out.csv"));
        await File.WriteAllTextAsync(source, "shop,amount,status\nNorth,0.10,paid\nSouth,5,open\nNorth,0.20,paid\nWest,9,paid\n");
        var definition = PipelineJson.Parse($$"""
            {
              "name": "sales",
              "steps": [
                { "id": "read", "task": "file.read-text", "input": { "value": { "path": {{System.Text.Json.JsonSerializer.Serialize(source)}} } } },
                { "id": "parse", "task": "table.from-csv", "input": { "fields": {
                    "text": { "from": "read" },
                    "columns": { "value": [{ "name": "amount", "type": "decimal" }] } } } },
                { "id": "paid", "task": "table.filter", "input": { "fields": {
                    "table": { "from": "parse" },
                    "conditions": { "value": [
                      { "column": "status", "operator": "equals", "value": "paid" },
                      { "column": "amount", "operator": "lessThan", "value": 1.5 }] } } } },
                { "id": "total", "task": "table.aggregate", "input": { "fields": {
                    "table": { "from": "paid" },
                    "groupBy": { "value": ["shop"] },
                    "aggregations": { "value": [{ "function": "sum", "column": "amount", "name": "total" }] } } } },
                { "id": "csv", "task": "table.to-csv", "input": { "fields": { "table": { "from": "total" } } } },
                { "id": "write", "task": "file.write-text", "input": { "fields": {
                    "path": { "value": {{System.Text.Json.JsonSerializer.Serialize(target)}} }, "text": { "from": "csv" } } } }
              ],
              "output": "write"
            }
            """);

        var result = await Fixture.Engine.Submit(Fixture.Engine.CreatePipeline(definition)).Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(target, result.GetOutput<string>());
        Assert.Equal("shop,total\r\nNorth,0.30\r\n", await File.ReadAllTextAsync(target));
    }
}
