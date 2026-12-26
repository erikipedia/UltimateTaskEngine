using System.Text.Json;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

public class TableTests
{
    private static readonly Column[] EveryType = [.. Enum.GetValues<ColumnType>().Select(t => new Column($"{t}", t))];

    [Fact]
    public void Json_round_trip_changes_nothing()
    {
        var table = new Table(
            EveryType,
            [
                ["Grüße \"x\"\r\n", long.MaxValue, 1.50m, 0.1, true, new DateOnly(2026, 2, 28), new DateTime(2026, 2, 28, 1, 2, 3, DateTimeKind.Utc).AddTicks(4567)],
                ["", long.MinValue, decimal.MaxValue, 1.7976931348623157E+308, false, DateOnly.MinValue, new DateTime(2026, 1, 1)],
                [null, null, null, null, null, null, null],
                ["5", 0L, 0.0000000000000000000000000001m, double.NaN, null, null, null],
                [null, null, null, double.NegativeInfinity, null, null, null],
                [null, null, null, 5E-324, null, null, null],
                [null, null, null, 0.30000000000000004, null, null, null],
            ]);

        // The settings that worker processes use.
        var json = JsonSerializer.Serialize(table, new WorkerProcessOptions().Json);
        var copy = JsonSerializer.Deserialize<Table>(json, new WorkerProcessOptions().Json)!;

        Assert.Equal(table.Columns, copy.Columns);
        Assert.Equal(table.Rows, copy.Rows);
        Assert.Equal("1.50", ((decimal)copy[0, "decimal"]!).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(DateTimeKind.Utc, ((DateTime)copy[0, "DateTime"]!).Kind);
        Assert.Equal(DateTimeKind.Unspecified, ((DateTime)copy[1, "DateTime"]!).Kind);
    }

    [Theory]
    [InlineData("[]", "must be a JSON object")]
    [InlineData("""{ "columns": [] }""", "rows")]
    [InlineData("""{ "columns": [], "rows": [], "extra": 1 }""", "extra")]
    [InlineData("""{ "columns": [{}], "rows": [] }""", "name")]
    [InlineData("""{ "columns": [{ "name": "a", "type": "money" }], "rows": [] }""", "Decimal")]
    [InlineData("""{ "columns": [{ "name": "a", "type": "7" }], "rows": [] }""", "can't have the type")]
    [InlineData("""{ "columns": [{ "name": "a" }, { "name": "A" }], "rows": [] }""", "More than one column")]
    [InlineData("""{ "columns": [{ "name": "a" }], "rows": [["x", "y"]] }""", "Row 1 has 2 values")]
    [InlineData("""{ "columns": [{ "name": "a", "type": "integer" }], "rows": [[1], [1.5]] }""", "row 2, column 'a'")]
    [InlineData("""{ "columns": [{ "name": "a" }], "rows": [[[1]]] }""", "not a list")]
    public void Bad_json_is_rejected(string json, string expected) =>
        Assert.Contains(expected, Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Table>(json)).Message);

    [Fact]
    public void Values_must_fit_their_columns()
    {
        Assert.Equal(5L, new Table([new Column("a", ColumnType.Integer)], [[5]])[0, "A"]);
        Assert.Equal(5m, new Table([new Column("a", ColumnType.Decimal)], [[5]])[0, "a"]);
        Assert.Contains("row 1, column 'a'", Assert.Throws<ArgumentException>(
            () => new Table([new Column("a", ColumnType.Integer)], [["5"]])).Message);
        Assert.Throws<ArgumentException>(() => new Table([new Column("a", ColumnType.Decimal)], [[0.1]]));
        Assert.Throws<ArgumentException>(() => new Table([new Column("a")], [["x", "y"]]));
        Assert.Throws<ArgumentException>(() => new Table([new Column(" ")], []));
    }

    [Fact]
    public void Table_does_not_change_when_its_source_does()
    {
        object?[] row = ["before"];
        var table = new Table([new Column("a")], [row]);

        row[0] = "after";

        Assert.Equal("before", table[0, "a"]);
    }

    [Fact]
    public void Local_times_become_utc()
    {
        var local = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Local);

        var stored = (DateTime)new Table([new Column("a", ColumnType.DateTime)], [[local]])[0, "a"]!;

        Assert.Equal((DateTimeKind.Utc, local.ToUniversalTime()), (stored.Kind, stored));
    }

    [Fact]
    public void Unknown_column_error_lists_the_columns() =>
        Assert.Contains("'id', 'name'", Assert.Throws<ArgumentException>(
            () => new Table([new Column("id"), new Column("name")], []).IndexOf("nmae")).Message);
}
