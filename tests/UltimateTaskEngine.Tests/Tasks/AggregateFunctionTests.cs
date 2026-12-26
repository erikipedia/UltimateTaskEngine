using System.Text.Json;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

/// <summary>The aggregate functions beyond sums and counts, and aggregates with conditions.</summary>
public sealed class AggregateFunctionTests : TaskRunner
{
    private static readonly Table Orders = NewTable(
        "shop item qty:Integer price:Decimal weight:Double paid:Boolean",
        ["N", "pear", 4, 1.5m, 2.0, true],
        ["N", null, 1, null, 4.0, false],
        ["N", "fig", 2, 2.5m, 4.0, true],
        ["N", "Fig", 2, 4.0m, 4.0, null],
        ["S", null, null, null, null, false]);

    private async Task<object?[]> Compute(Table table, params Aggregation[] aggregations) =>
        [.. (await Run<Table>("table.aggregate", new AggregateInput(table, [], aggregations))).Rows[0]];

    [Fact]
    public async Task Median_is_the_middle_value_or_the_average_of_two()
    {
        var result = await Run<Table>("table.aggregate", new AggregateInput(Orders, ["shop"],
        [
            new(AggregateFunction.Median, "qty"),
            new(AggregateFunction.Median, "price"),
            new(AggregateFunction.Median, "weight"),
        ]));

        Assert.Equal(["shop,Median_qty,Median_price,Median_weight", "N,2,2.5,4", "S,NULL,NULL,NULL"], Lines(result));
        Assert.Equal([ColumnType.Text, ColumnType.Decimal, ColumnType.Decimal, ColumnType.Double], result.Columns.Select(c => c.Type));
        Assert.Equal([2.5m], await Compute(NewTable("a:Integer", [4], [1], [3], [2]), new Aggregation(AggregateFunction.Median, "a")));
    }

    [Fact]
    public async Task Mode_is_the_first_of_the_most_frequent_and_modes_are_all_of_them()
    {
        Aggregation[] both = [new(AggregateFunction.Mode, "a"), new(AggregateFunction.Modes, "a")];

        Assert.Equal([3L, "[3,1]"], await Compute(NewTable("a:Integer", [2], [3], [1], [1], [3], [null], [null], [null]), both));
        Assert.Equal([null, "[]"], await Compute(NewTable("a:Integer", [[null]]), both));
        Assert.Equal([null, "[]"], await Compute(NewTable("a"), both));

        var ignoring = new AggregateInput(NewTable("a", ["x"], ["Y"], ["y"]), [], both, IgnoreCase: true);
        Assert.Equal(["Mode_a,Modes_a", "Y,[\"Y\"]"], await RunToLines("table.aggregate", ignoring));
    }

    [Fact]
    public async Task First_and_last_leave_out_nulls() =>
        Assert.Equal(
            ["shop,First_item,Last_item,First_price", "N,pear,Fig,1.5", "S,NULL,NULL,NULL"],
            await RunToLines("table.aggregate", new AggregateInput(Orders, ["shop"],
            [
                new(AggregateFunction.First, "item"), new(AggregateFunction.Last, "item"), new(AggregateFunction.First, "price"),
            ])));

    [Fact]
    public async Task Standard_deviation_comes_in_two_kinds()
    {
        Aggregation[] both = [new(AggregateFunction.StandardDeviationSample, "a"), new(AggregateFunction.StandardDeviationPopulation, "a")];

        var some = await Compute(NewTable("a:Integer", [2], [4], [4], [4], [5], [5], [7], [9], [null]), both);
        Assert.Equal(2.138089935299395, (double)some[0]!, 12);
        Assert.Equal(2.0, (double)some[1]!, 12);
        Assert.Equal([null, 0.0], await Compute(NewTable("a:Decimal", [5m]), both));
        Assert.Equal([null, null], await Compute(NewTable("a:Double"), both));

        // Large values that differ little lose everything if their squares are added up first.
        var large = await Compute(NewTable("a:Double", [1e9 + 4], [1e9 + 7], [1e9 + 13], [1e9 + 16]), both);
        Assert.Equal(Math.Sqrt(30), (double)large[0]!, 9);
    }

    [Fact]
    public async Task Json_arrays_hold_values_or_objects()
    {
        var result = await Run<Table>("table.aggregate", new AggregateInput(Orders, ["shop"],
        [
            new(AggregateFunction.JsonArray, "item"),
            new(AggregateFunction.JsonArray, Name: "lines", Columns: ["item", "price", "paid"]),
        ]));

        Assert.Equal("""["pear","fig","Fig"]""", result.Rows[0][1]);
        Assert.Equal("[]", result.Rows[1][1]);
        var lines = JsonSerializer.Deserialize<JsonElement>((string)result.Rows[0][2]!);
        Assert.Equal(4, lines.GetArrayLength());
        Assert.Equal("""{"item":"pear","price":1.5,"paid":true}""", lines[0].GetRawText());
        Assert.Equal("""{"item":null,"price":null,"paid":false}""", lines[1].GetRawText());
    }

    [Fact]
    public async Task Children_turns_json_objects_back_into_rows()
    {
        var table = await Run<Table>("table.aggregate", new AggregateInput(
            Orders, ["shop"], [new(AggregateFunction.JsonArray, Name: "lines", Columns: ["item", "price"])]));

        Assert.Equal(
            ["shop,item,price", "N,pear,1.5", "N,NULL,NULL", "N,fig,2.5", "N,Fig,4.0", "S,NULL,NULL"],
            await RunToLines("table.children", new ChildrenInput(
                table, "lines", ["shop"], [new JsonField("item"), new JsonField("price", Type: ColumnType.Decimal)])));
    }

    [Fact]
    public async Task Conditions_say_which_rows_count_and_groups_stay() =>
        Assert.Equal(
            ["shop,Count,paid,paidQty,either", "N,4,2,6,3", "S,1,0,NULL,0"],
            await RunToLines("table.aggregate", new AggregateInput(Orders, ["shop"],
            [
                new(AggregateFunction.Count),
                new(AggregateFunction.Count, Name: "paid", Where: [new("paid", FilterOperator.Equals, true)]),
                new(AggregateFunction.Sum, "qty", "paidQty", Where: [new("paid", FilterOperator.Equals, true)]),
                new(
                    AggregateFunction.Count,
                    Name: "either",
                    Where: [new("paid", FilterOperator.Equals, true), new("price", FilterOperator.GreaterThan, 3)],
                    Match: FilterMatch.Any),
            ])));

    [Fact]
    public async Task Mean_is_average()
    {
        Assert.Equal(["Average_qty", "2.25"], await RunToLines("table.aggregate", new AggregateInput(Orders, [], [new(AggregateFunction.Mean, "qty")])));

        var pipeline = Fixture.Engine.CreatePipeline(PipelineJson.Parse("""
            {
              "name": "mean",
              "steps": [
                { "id": "csv", "task": "table.from-csv", "input": { "fields": {
                    "text": { "value": "a\n1\n2\n" }, "columns": { "value": [{ "name": "a", "type": "integer" }] } } } },
                { "id": "mean", "task": "table.aggregate", "input": { "fields": {
                    "table": { "from": "csv" },
                    "groupBy": { "value": [] },
                    "aggregations": { "value": [
                      { "function": "mean", "column": "a" },
                      { "function": "count", "name": "big", "where": [{ "column": "a", "operator": "in", "values": [2, 3] }] }] } } } }
              ],
              "output": "mean"
            }
            """));
        var result = await Fixture.Engine.Submit(pipeline).Completion.WaitAsync(EngineFixture.Limit);
        Assert.Equal(["Average_a,big", "1.5,1"], Lines(result.GetOutput<Table>()));
    }

    [Fact]
    public async Task Mistakes_are_explained()
    {
        async Task Fails(string expected, Aggregation aggregation) =>
            Assert.Contains(expected, (await RunToError("table.aggregate", new AggregateInput(Orders, [], [aggregation]))).Message);

        await Fails("Median only works on numbers, but column 'item' holds Text", new(AggregateFunction.Median, "item"));
        await Fails("only works on numbers", new(AggregateFunction.StandardDeviationSample, "paid"));
        await Fails("Average only works on numbers", new(AggregateFunction.Mean, "item"));
        await Fails("First needs a column", new(AggregateFunction.First));
        await Fails("Several columns only work with JsonArray", new(AggregateFunction.Sum, Columns: ["qty"]));
        await Fails("without a single column", new(AggregateFunction.JsonArray, "qty", Columns: ["price"]));
        await Fails("At least one condition", new(AggregateFunction.Count, Where: []));
        await Fails("no column 'nope'", new(AggregateFunction.Count, Where: [new("nope", FilterOperator.IsNull)]));
        await Fails("Unknown aggregate function", new((AggregateFunction)99, "qty"));
    }

    [Fact]
    public async Task Pivot_takes_the_new_functions() =>
        Assert.Equal(
            ["qty,N,S", "4,pear,NULL", "1,NULL,NULL", "2,fig,NULL", "NULL,NULL,NULL", "NULL,pear,NULL"],
            await RunToLines("table.pivot", new PivotInput(Orders, ["qty"], "shop", "item", AggregateFunction.First, TotalRow: true)));
}
