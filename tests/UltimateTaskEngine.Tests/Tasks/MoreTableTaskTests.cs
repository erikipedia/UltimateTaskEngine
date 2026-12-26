using Microsoft.Extensions.Logging;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

public class MoreTableTaskTests : TaskRunner
{
    private static readonly Table Sales = NewTable(
        "shop month:Integer price:Decimal", ["N", 1, 10m], ["N", 1, 20m], ["N", 2, 60m], ["S", 2, 5m]);

    // --- limit and round

    [Theory]
    [InlineData(2, 0, "1,2")]
    [InlineData(2, 2, "3")]
    [InlineData(0, 0, "")]
    [InlineData(9, 9, "")]
    public async Task Limit_keeps_the_first_rows(int count, int skip, string expected)
    {
        var table = await Run<Table>("table.limit", new LimitInput(NewTable("a:Integer", [1], [2], [3]), count, skip));

        Assert.Equal(expected, string.Join(',', table.Rows.Select(r => r[0])));
    }

    [Fact]
    public async Task Limit_cannot_be_negative() =>
        Assert.Contains("negative", (await RunToError("table.limit", new LimitInput(Sales, -1))).Message);

    [Fact]
    public async Task Round_goes_away_from_zero()
    {
        var table = NewTable("a:Decimal b:Double c:Decimal", [2.345m, -2.5, 2.345m], [-2.345m, 0.125, null], [null, double.NaN, 1m]);

        Assert.Equal(
            ["a,b,c", "2.35,-2.5,2.345", "-2.35,0.13,NULL", "NULL,NaN,1"],
            await RunToLines("table.round", new RoundInput(table, ["a", "b"], 2)));
        Assert.Equal(["c", "3"], (await RunToLines("table.round", new RoundInput(NewTable("c:Decimal", [2.5m]), ["c"]))));
        Assert.Contains("holds Text", (await RunToError("table.round", new RoundInput(Sales, ["shop"]))).Message);
        Assert.Contains("16 decimals", (await RunToError("table.round", new RoundInput(Sales, ["price"], 16))).Message);
    }

    // --- pivot totals

    [Fact]
    public async Task Pivot_totals_come_from_the_original_values()
    {
        // The average of everything in N is 30. The average of its averages would be 37.5.
        var input = new PivotInput(Sales, ["shop"], "month", "price", AggregateFunction.Average, TotalColumn: true, TotalRow: true);

        Assert.Equal(["shop,1,2,Total", "N,15,60,30", "S,NULL,5,5", "Total,15,32.5,23.75"], await RunToLines("table.pivot", input));
        Assert.Equal(["shop,1,2", "N,15,60", "S,NULL,5"], await RunToLines("table.pivot", input with { TotalColumn = false, TotalRow = false }));
    }

    // --- dates

    [Fact]
    public async Task Date_parts_become_numbers()
    {
        var table = NewTable("d:Date t:DateTime", [new DateOnly(2026, 2, 3), new DateTime(2026, 4, 5, 6, 7, 8)], [null, null]);

        foreach (var (column, part, expected) in new[]
        {
            ("d", DateUnit.Year, 2026L), ("d", DateUnit.Month, 2L), ("d", DateUnit.Day, 3L),
            ("t", DateUnit.Hour, 6L), ("t", DateUnit.Minute, 7L), ("t", DateUnit.Second, 8L),
        })
        {
            var result = await Run<Table>("table.date-part", new DatePartInput(table, column, part));
            Assert.Equal($"{part}_{column}", result.Columns[2].Name);
            Assert.Equal([expected, null], result.Rows.Select(r => r[2]));
        }

        Assert.Contains("without a time", (await RunToError("table.date-part", new DatePartInput(table, "d", DateUnit.Hour))).Message);
        Assert.Contains("holds Text", (await RunToError("table.date-part", new DatePartInput(Sales, "shop", DateUnit.Year))).Message);
    }

    [Theory]
    [InlineData(1, DateUnit.Month, "2026-02-28T10:00:00.0000000Z")]
    [InlineData(-1, DateUnit.Year, "2025-01-31T10:00:00.0000000Z")]
    [InlineData(1, DateUnit.Day, "2026-02-01T10:00:00.0000000Z")]
    [InlineData(-11, DateUnit.Hour, "2026-01-30T23:00:00.0000000Z")]
    [InlineData(90, DateUnit.Minute, "2026-01-31T11:30:00.0000000Z")]
    [InlineData(1, DateUnit.Second, "2026-01-31T10:00:01.0000000Z")]
    public async Task Dates_can_be_moved(int amount, DateUnit unit, string expected)
    {
        var table = NewTable("t:DateTime x", [new DateTime(2026, 1, 31, 10, 0, 0, DateTimeKind.Utc), "a"], [null, "b"]);

        Assert.Equal(["t,x", $"{expected},a", "NULL,b"], await RunToLines("table.date-add", new DateAddInput(table, "t", amount, unit)));
        Assert.Equal(
            ["t,x,due", $"2026-01-31T10:00:00.0000000Z,a,{expected}", "NULL,b,NULL"],
            await RunToLines("table.date-add", new DateAddInput(table, "t", amount, unit, "due")));
    }

    [Fact]
    public async Task Dates_stay_dates_and_have_limits()
    {
        var table = NewTable("d:Date", [new DateOnly(9999, 12, 30)]);

        Assert.Equal(["d", "9999-12-31"], await RunToLines("table.date-add", new DateAddInput(table, "d", 1, DateUnit.Day)));
        Assert.Contains("row 1, column 'd'", (await RunToError("table.date-add", new DateAddInput(table, "d", 2, DateUnit.Day))).Message);
    }

    // --- compare

    [Fact]
    public async Task Compare_finds_what_changed()
    {
        var before = NewTable("id:Integer name price:Decimal", [1, "same", 1.5m], [2, "old", 2m], [3, "gone", null], [4, null, 4m]);
        var after = NewTable("price:Decimal id:Integer name", [5m, 5, "new"], [null, 4, null], [2m, 2, "renamed"], [1.50m, 1, "same"]);

        Assert.Equal(
            [
                "Change,id,price,Old_price,name,Old_name",
                "Added,5,5,NULL,new,NULL",
                "Changed,4,NULL,4,NULL,NULL",
                "Changed,2,2,2,renamed,old",
                "Removed,3,NULL,NULL,NULL,gone",
            ],
            await RunToLines("table.compare", new CompareInput(before, after, ["ID"])));
    }

    [Fact]
    public async Task Compare_mistakes_are_explained()
    {
        var table = NewTable("id name", ["1", "a"], ["1", "b"], [null, "c"]);
        var one = NewTable("id name", ["1", "a"]);

        Assert.Contains("old table, row 2 has the same key", (await RunToError("table.compare", new CompareInput(table, one, ["id"]))).Message);
        Assert.Contains("new table, row 3 has no key", (await RunToError(
            "table.compare", new CompareInput(one, NewTable("id name", ["1", "a"], ["2", "b"], [null, "c"]), ["id"]))).Message);
        Assert.Contains("Only the old table has a column 'name'", (await RunToError("table.compare", new CompareInput(one, NewTable("id"), ["id"]))).Message);
        Assert.Contains("Convert", (await RunToError("table.compare", new CompareInput(one, NewTable("id name:Integer"), ["id"]))).Message);
        Assert.Contains("key column", (await RunToError("table.compare", new CompareInput(one, one, []))).Message);
    }

    // --- json

    [Fact]
    public async Task Json_objects_become_rows()
    {
        const string json = """
            { "data": { "items": [
              { "id": 1, "who": { "name": "Ann" }, "day": "12/31/2026", "tags": ["a", {"b":1}], "a.b": 1.50 },
              { "id": null, "who": null } ] } }
            """;
        JsonField[] fields =
        [
            new("id", Type: ColumnType.Integer), new("name", "who.name"), new("day", Type: ColumnType.Date, Format: "MM/dd/yyyy"),
            new("tags"), new("a.b"),
        ];

        Assert.Equal(
            ["id,name,day,tags,a.b", """1,Ann,2026-12-31,["a", {"b":1}],1.50""", "NULL,NULL,NULL,NULL,NULL"],
            await RunToLines("table.from-json", new FromJsonInput(json, fields, "data.items")));
        Assert.Equal(["x,y", "1,NULL", "NULL,true"], await RunToLines("table.from-json", new FromJsonInput("""[{"x":1},{"y":true}]""")));
        Assert.Equal(["x", "1"], await RunToLines("table.from-json", new FromJsonInput("""{"x":1}""")));
    }

    [Theory]
    [InlineData("{", null, "isn't valid JSON")]
    [InlineData("""[{"id":1},2]""", null, "Item 2 of the JSON isn't an object")]
    [InlineData("""{"a":{}}""", "a.b", "no 'a.b'")]
    [InlineData("""[{"id":1},{"id":"x"}]""", null, "item 2 of the JSON, field 'id': 'x'")]
    public async Task Json_mistakes_are_explained(string json, string? path, string expected) =>
        Assert.Contains(expected, (await RunToError(
            "table.from-json", new FromJsonInput(json, [new JsonField("id", Type: ColumnType.Integer)], path))).Message);

    [Fact]
    public async Task Misspelled_field_gives_a_warning()
    {
        await Run<Table>("table.from-json", new FromJsonInput("""[{"id":1}]""", [new JsonField("id"), new JsonField("Id2", "ID")]));

        Assert.Contains("the field ID", Assert.Single(Fixture.Log.Entries, e => e.Level == LogLevel.Warning).Message);
    }

    [Fact]
    public async Task Json_round_trip_changes_nothing()
    {
        Column[] columns = [.. Enum.GetValues<ColumnType>().Select(t => new Column($"{t} \"x\"", t))];
        var table = new Table(
            columns,
            [
                ["Grüße \"x\"\n", long.MaxValue, 1.50m, 0.30000000000000004, true, new DateOnly(2026, 1, 2), new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)],
                ["", null, null, double.NaN, false, null, null],
                [null, null, null, null, null, null, null],
            ]);

        var json = await Run<string>("table.to-json", new ToJsonInput(table));
        var copy = await Run<Table>("table.from-json", new FromJsonInput(json, [.. columns.Select(c => new JsonField(c.Name, Type: c.Type))]));

        Assert.Equal(table.Columns, copy.Columns);
        Assert.Equal(table.Rows, copy.Rows);
        Assert.Equal("[]", await Run<string>("table.to-json", new ToJsonInput(NewTable("a"))));
    }

    [Fact]
    public async Task Object_fields_become_columns()
    {
        var table = NewTable("a j b", ["1", """{"x":{"y":7},"z":"t"}""", "2"], ["3", null, "4"], ["5", "null", "6"]);
        JsonField[] fields = [new("y", "x.y", ColumnType.Integer), new("z")];

        Assert.Equal(
            ["a,y,z,b", "1,7,t,2", "3,NULL,NULL,4", "5,NULL,NULL,6"],
            await RunToLines("table.expand-object", new ExpandObjectInput(table, "j", fields)));
        Assert.Equal("a,j,y,z,b", (await RunToLines("table.expand-object", new ExpandObjectInput(table, "j", fields, KeepColumn: true)))[0]);
        Assert.Contains("row 2, column 'j'", (await RunToError("table.expand-object", new ExpandObjectInput(
            NewTable("j", ["{}"], ["[1]"]), "j", fields))).Message);
    }
}
