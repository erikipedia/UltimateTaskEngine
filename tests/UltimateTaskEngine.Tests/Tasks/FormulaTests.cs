using System.Text.Json;
using UltimateTaskEngine.Tasks;
using ColumnFormula = UltimateTaskEngine.Tasks.CalculateInput;

namespace UltimateTaskEngine.Tests.Tasks;

public sealed class FormulaTests : TaskRunner
{
    private static readonly DateTimeOffset Now = new(2026, 3, 31, 23, 59, 58, TimeSpan.Zero);

    // One row with every type, and a null of most.
    private static readonly Table Row = NewTable(
        "qty:Integer price:Decimal weight:Double name paid:Boolean ordered:Date seen:DateTime none:Integer nothing noflag:Boolean noday:Date",
        [
            3, 2.50m, 0.1, "Tea", true, new DateOnly(2026, 1, 31), new DateTime(2026, 2, 1, 10, 30, 5, DateTimeKind.Utc),
            null, null, null, null,
        ]);

    [Theory]

    // Arithmetic and types
    [InlineData("1 + 2 * 3", "Integer 7")]
    [InlineData("(1 + 2) * 3 - -1", "Integer 10")]
    [InlineData("1 / 2", "Decimal 0.5")]
    [InlineData("0.1 + 0.2", "Decimal 0.3")]
    [InlineData("qty * price", "Decimal 7.50")]
    [InlineData("QTY * [Weight] * 10", "Double 3.0000000000000004")]
    [InlineData("2 ** 3 ** 2", "Double 512")]
    [InlineData("-2 ** 2", "Double -4")]
    [InlineData("-price", "Decimal -2.50")]
    [InlineData("qty + none", "Integer NULL")]
    [InlineData("qty + null", "Integer NULL")]

    // Comparisons and logic, with three values as in SQL
    [InlineData("qty = 3.0 and weight = 0.1", "Boolean true")]
    [InlineData("name = 'tea'", "Boolean false")]
    [InlineData("name <> 'tea'", "Boolean true")]
    [InlineData("none = 1", "Boolean NULL")]
    [InlineData("not (none = 1)", "Boolean NULL")]
    [InlineData("none = 1 or paid", "Boolean true")]
    [InlineData("none = 1 and paid", "Boolean NULL")]
    [InlineData("none = 1 and not paid", "Boolean false")]
    [InlineData("AND(paid, qty > 1, noflag)", "Boolean NULL")]
    [InlineData("OR(noflag, paid)", "Boolean true")]
    [InlineData("qty in (1, 2, 3)", "Boolean true")]
    [InlineData("qty not in (1, 2)", "Boolean true")]
    [InlineData("qty not in (1, none)", "Boolean NULL")]
    [InlineData("name in ('Tea')", "Boolean true")]
    [InlineData("ordered > '2026-01-30'", "Boolean true")]
    [InlineData("ordered < '2026-01-31 08:00'", "Boolean true")]
    [InlineData("seen >= ordered", "Boolean true")]
    [InlineData("qty = 0 or 10 / (qty - 3) > 1", "ERROR divide by zero")]
    [InlineData("qty = 3 or 10 / (qty - 3) > 1", "Boolean true")]

    // Choices
    [InlineData("IF(qty > 2, price * 0.9, price)", "Decimal 2.250")]
    [InlineData("if(none > 2, 1, 2.5)", "Decimal 2.5")]
    [InlineData("IF(none > 2, 1)", "Integer NULL")]
    [InlineData("IF(qty = 3, 0, 1 / (qty - 3))", "Decimal 0")]
    [InlineData("IFS(qty > 5, 'many', qty > 2, 'some', true, 'few')", "Text some")]
    [InlineData("SWITCH(name, 'Tea', 1, 'Milk', 2)", "Integer 1")]
    [InlineData("SWITCH(name, 'Milk', 1, 0)", "Integer 0")]
    [InlineData("SWITCH(nothing, null, 1, 0)", "Integer 0")]
    [InlineData("ISNULL(none) and not ISNULL(qty)", "Boolean true")]
    [InlineData("COALESCE(none, null, price)", "Decimal 2.50")]

    // Numbers
    [InlineData("ROUND(2.5)", "Decimal 3")]
    [InlineData("ROUND(-2.345, 2)", "Decimal -2.35")]
    [InlineData("FLOOR(-2.1)", "Decimal -3")]
    [InlineData("CEILING(2.11, 1)", "Decimal 2.2")]
    [InlineData("TRUNC(-2.7)", "Decimal -2")]
    [InlineData("FLOOR(qty)", "Integer 3")]
    [InlineData("ABS(-price)", "Decimal 2.50")]
    [InlineData("MIN(qty, none, price)", "Decimal 2.50")]
    [InlineData("MAX(ordered, noday)", "Date 2026-01-31")]
    [InlineData("MOD(-1, 3)", "Integer 2")]
    [InlineData("MOD(1, -3)", "Integer -2")]
    [InlineData("MOD(7.5, 2)", "Decimal 1.5")]
    [InlineData("MOD(1, 0)", "ERROR divide by zero")]
    [InlineData("SQRT(16)", "Double 4")]
    [InlineData("SQRT(-1)", "ERROR isn't a number")]
    [InlineData("POWER(10, 400)", "ERROR too large")]
    [InlineData("9223372036854775807 + 1", "ERROR overflow")]
    [InlineData("weight / 0", "ERROR divide by zero")]
    [InlineData("ROUND(price, 99)", "ERROR 99 decimals")]

    // Text
    [InlineData("CONCAT(name, ' x', qty, nothing, ' ', ordered)", "Text Tea x3 2026-01-31")]
    [InlineData("LEFT(name, 2)", "Text Te")]
    [InlineData("LEFT(name, 9)", "Text Tea")]
    [InlineData("RIGHT(name, 2)", "Text ea")]
    [InlineData("RIGHT(name, 9)", "Text Tea")]
    [InlineData("MID(name, 2, 1)", "Text e")]
    [InlineData("MID(name, 9, 1)", "Text ")]
    [InlineData("LEFT(name, -1)", "ERROR can't be negative")]
    [InlineData("LEN(CONCAT(name, name))", "Integer 6")]
    [InlineData("LEN(nothing)", "Integer NULL")]
    [InlineData("CONCAT(UPPER(name), LOWER(name), TRIM('  a '))", "Text TEAteaa")]
    [InlineData("SUBSTITUTE(name, 'T', 'S')", "Text Sea")]
    [InlineData("CONTAINS(name, 'e') and STARTSWITH(name, 'T') and not ENDSWITH(name, 'T')", "Boolean true")]
    [InlineData("\"it's\"", "Text it's")]
    [InlineData(@"'C:\\new it\'s'", @"Text C:\new it's")]

    // Other types
    [InlineData("NUMBER('1.50') + 1", "Decimal 2.50")]
    [InlineData("NUMBER(name)", "ERROR 'Tea' can't be converted")]
    [InlineData("INTEGER(4.0)", "Integer 4")]
    [InlineData("INTEGER(4.5)", "ERROR '4.5' can't be converted")]
    [InlineData("DATE('31.01.2026', 'dd.MM.yyyy') = ordered", "Boolean true")]
    [InlineData("DATE(2026, 2, 28)", "Date 2026-02-28")]
    [InlineData("DATE(2026, 2, 30)", "ERROR row 1")]
    [InlineData("DATE(seen)", "Date 2026-02-01")]
    [InlineData("TEXT(price)", "Text 2.50")]
    [InlineData("TEXT(1234.5, '#,##0.00')", "Text 1,234.50")]
    [InlineData("TEXT(1234.5, '#,##0.00', 'de-DE')", "Text 1.234,50")]
    [InlineData("TEXT(ordered, 'd. MMMM yyyy', 'de-DE')", "Text 31. Januar 2026")]
    [InlineData("TEXT(seen, 'HH:mm dd.MM')", "Text 10:30 01.02")]
    [InlineData("TEXT(noday, 'yyyy')", "Text NULL")]

    // Dates
    [InlineData("NOW()", "DateTime 2026-03-31T23:59:58Z")]
    [InlineData("TODAY()", "Date 2026-03-31")]
    [InlineData("YEAR(ordered) * 100 + MONTH(ordered)", "Integer 202601")]
    [InlineData("HOUR(seen) * 60 + MINUTE(seen)", "Integer 630")]
    [InlineData("DATEADD(ordered, 1, 'month')", "Date 2026-02-28")]
    [InlineData("DATEADD(seen, -qty, 'Hour')", "DateTime 2026-02-01T07:30:05Z")]
    [InlineData("DATEADD(ordered, 9999, 'year')", "ERROR years 1 to 9999")]
    [InlineData("DATEDIFF(ordered, TODAY(), 'month')", "Integer 2")]
    [InlineData("DATEDIFF(ordered, '2026-02-28', 'month')", "Integer 1")]
    [InlineData("DATEDIFF(TODAY(), ordered, 'day')", "Integer -59")]
    [InlineData("DATEDIFF('2024-02-29', '2025-02-28', 'year')", "Integer 1")]
    [InlineData("DATEDIFF('2024-03-01', '2025-02-28', 'year')", "Integer 0")]
    [InlineData("DATEDIFF(ordered, seen, 'hour')", "Integer 34")]
    public void Formulas_give(string text, string expected)
    {
        var formula = new Formula(text, Row, null, Now);
        string actual;
        try
        {
            actual = $"{formula.Type} {(formula.Compute(Row.Rows[0], 0) is { } value ? Cell.ToText(value) : "NULL")}";

            // What a task would check when it makes the table.
            _ = new Table([new Column("x", formula.Type!.Value)], [[formula.Compute(Row.Rows[0], 0)]]);
        }
        catch (InvalidDataException exception)
        {
            Assert.StartsWith("ERROR ", expected);
            Assert.Contains(expected[6..], exception.Message, StringComparison.OrdinalIgnoreCase);
            return;
        }

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("1 +", "position")]
    [InlineData("oops + 1", "no column or value 'oops'. There are: 'qty', 'price'")]
    [InlineData("VLOOKUP(qty)", "no function 'VLOOKUP'. There are: ABS, AND")]
    [InlineData("a & b", "no column")]
    [InlineData("name & 'x'", "CONCAT")]
    [InlineData("qty ^ 2", "**")]
    [InlineData("qty % 2", "MOD")]
    [InlineData("price * 50%", "0.5 instead of 50%")]
    [InlineData("'it''s'", "other kind")]
    [InlineData("größe", "square brackets")]
    [InlineData("qty ? 1 : 2", "IF(")]
    [InlineData("name like 'T%'", "CONTAINS")]
    [InlineData("qty | 1", "BitwiseOr")]
    [InlineData("qty!", "isn't supported")]
    [InlineData("(1, 2)", "isn't supported")]
    [InlineData("'10' + 1", "NUMBER")]
    [InlineData("name + 'x'", "needs a number, not Text")]
    [InlineData("qty = '3'", "one type")]
    [InlineData("ordered > 'soon'", "yyyy-MM-dd")]
    [InlineData("ordered + 1", "DATEADD")]
    [InlineData("1 < qty < 3", "one type")]
    [InlineData("not qty = 3", "NOT needs Boolean, not Integer")]
    [InlineData("IF(qty, 1, 2)", "needs Boolean")]
    [InlineData("IF(paid, 1, 'x')", "one type")]
    [InlineData("IF(paid)", "takes 2 to 3 arguments, not 1")]
    [InlineData("NOW(1)", "no arguments")]
    [InlineData("IFS(paid, 1, 2)", "pairs")]
    [InlineData("LEN(qty)", "LEN needs Text, not Integer")]
    [InlineData("LEFT(name, 1.5)", "needs Integer, not Decimal")]
    [InlineData("TEXT(ordered, 'yyyy-mm-dd')", "Months are MM")]
    [InlineData("TEXT(ordered, 'mm/dd/yyyy')", "Months are MM")]
    [InlineData("TEXT(ordered, name)", "fixed text")]
    [InlineData("TEXT(price, '0', 'xx-Nowhere')", "no region")]
    [InlineData("DATEADD(ordered, 1, 'week')", "'day'")]
    [InlineData("DATEADD(ordered, 1, 'hour')", "without a time")]
    [InlineData("HOUR(ordered)", "without a time")]
    public void Mistakes_are_found_before_the_first_row(string text, string expected)
    {
        var message = Assert.Throws<ArgumentException>(() => new Formula(text, Row, null, Now)).Message;

        Assert.StartsWith("In the formula", message);
        Assert.Contains(expected, message, StringComparison.Ordinal);
    }

    [Fact]
    public void Huge_formulas_are_refused_instead_of_crashing()
    {
        Assert.Contains("levels deep", Assert.Throws<ArgumentException>(() => new Formula(string.Join('+', Enumerable.Repeat("1", 4000)), Row, null, Now)).Message);
        Assert.Contains("characters", Assert.Throws<ArgumentException>(() => new Formula(new string('1', 9000), Row, null, Now)).Message);
        Assert.Equal(200L, new Formula(string.Join('+', Enumerable.Repeat("1", 200)), Row, null, Now).Compute(Row.Rows[0], 0));
    }

    [Fact]
    public async Task Calculate_adds_or_replaces_a_column()
    {
        var table = NewTable("item qty:Integer price:Decimal", ["tea", 20, 2m], ["milk", 1, null]);
        var input = new ColumnFormula(table, "total", "ROUND(qty * price * factor, 2)", new Dictionary<string, object?> { ["Factor"] = 0.5m });

        Assert.Equal(["item,qty,price,total", "tea,20,2,20.0", "milk,1,NULL,NULL"], await RunToLines("table.calculate", input));
        Assert.Contains("already is", (await RunToError("table.calculate", input with { Name = "PRICE" })).Message);
        Assert.Equal(["item,qty,Price", "tea,20,20.0", "milk,1,NULL"], await RunToLines("table.calculate", input with { Name = "Price", Replace = true }));
        Assert.Contains("always null", (await RunToError("table.calculate", input with { Formula = "null" })).Message);
        Assert.Contains("row 2", (await RunToError("table.calculate", input with { Formula = "1 / (qty - 1)" })).Message);
        Assert.Contains("both a column and a value", (await RunToError("table.calculate", input with
        {
            Values = new Dictionary<string, object?> { ["QTY"] = 1 },
        })).Message);

        var empty = await Run<Table>("table.calculate", input with { Table = NewTable("qty:Integer price:Decimal") });
        Assert.Equal(new Column("total", ColumnType.Decimal), empty.Columns[2]);
    }

    [Fact]
    public async Task Filter_takes_a_formula_instead_of_conditions()
    {
        var table = NewTable("id:Integer region total:Decimal", [1, "N", 5m], [2, "S", 50m], [3, "N", 500m], [4, null, 7m]);

        Assert.Equal(["id,region,total", "1,N,5", "2,S,50"], await RunToLines(
            "table.filter", new FilterInput(table, Formula: "(region = 'N' and total < 10) or total * 2 = 100")));
        Assert.Equal(["id,region,total", "2,S,50"], await RunToLines("table.filter", new FilterInput(table, Formula: "not (region = 'N')")));
        Assert.Contains("true or false", (await RunToError("table.filter", new FilterInput(table, Formula: "total"))).Message);
        Assert.Contains("either", (await RunToError("table.filter", new FilterInput(
            table, [new FilterCondition("id", FilterOperator.IsNull)], Formula: "true"))).Message);
        Assert.Contains("At least one", (await RunToError("table.filter", new FilterInput(table))).Message);
        Assert.Contains("only for a formula", (await RunToError("table.filter", new FilterInput(
            table, [new FilterCondition("id", FilterOperator.IsNull)], Values: new Dictionary<string, object?>()))).Message);
    }

    [Fact]
    public async Task Values_come_from_the_pipelines_input_and_now_from_the_run()
    {
        var pipeline = Fixture.Engine.CreatePipeline(PipelineJson.Parse("""
            {
              "name": "formulas",
              "steps": [
                { "id": "rows", "task": "table.from-csv", "input": { "fields": {
                    "text": { "value": "id,day\n1,2026-01-01\n2,2026-06-01\n" },
                    "columns": { "value": [{ "name": "day", "type": "date" }] } } } },
                { "id": "recent", "task": "table.filter", "input": { "fields": {
                    "table": { "from": "rows" },
                    "formula": { "value": "day >= since or ISNULL(since)" },
                    "values": { "fields": { "since": { "from": "$input.since" } } } } } },
                { "id": "stamped", "task": "table.calculate", "input": { "fields": {
                    "table": { "from": "recent" }, "name": { "value": "at" }, "formula": { "value": "NOW()" } } } }
              ],
              "output": "stamped"
            }
            """));

        var handle = Fixture.Engine.Submit(pipeline, JsonSerializer.SerializeToElement(new { since = "2026-02-01" }));
        var table = (await handle.Completion.WaitAsync(EngineFixture.Limit)).GetOutput<Table>();
        var all = Fixture.Engine.Submit(pipeline, JsonSerializer.SerializeToElement(new { since = (string?)null }));

        Assert.Equal("2", Assert.Single(table.Rows)[0]);
        Assert.Equal(handle.Run.CreatedAt.UtcDateTime, table.Rows[0][2]);
        Assert.Equal(2, (await all.Completion.WaitAsync(EngineFixture.Limit)).GetOutput<Table>().Rows.Count);
    }

    [Theory]
    [InlineData(RoundDirection.Nearest, "1.2,-1.2,1.15")]
    [InlineData(RoundDirection.Floor, "1.1,-1.2,1.15")]
    [InlineData(RoundDirection.Ceiling, "1.2,-1.1,1.15")]
    [InlineData(RoundDirection.TowardZero, "1.1,-1.1,1.15")]
    public async Task Round_goes_the_way_it_is_told(RoundDirection direction, string expected)
    {
        // As a double, 1.15 is a little less than 1.15. People expect it to be treated as what they see.
        var one = await Run<Table>("table.round", new RoundInput(NewTable("a:Decimal b:Double", [1.15m, -1.15]), ["a", "b"], 1, direction));
        var two = await Run<Table>("table.round", new RoundInput(NewTable("c:Double", [1.15]), ["c"], 2, direction));

        Assert.Equal(expected, $"{Cell.ToText(one.Rows[0][0])},{Cell.ToText(one.Rows[0][1])},{Cell.ToText(two.Rows[0][0])}");
    }

    [Fact]
    public void Rounding_keeps_large_and_odd_doubles()
    {
        foreach (var number in new[] { 123456789012345.67, 1e300, double.NaN, double.PositiveInfinity, -0.5 })
        {
            Assert.Equal(number, Rounding.Round(number, 2));
        }
    }
}
