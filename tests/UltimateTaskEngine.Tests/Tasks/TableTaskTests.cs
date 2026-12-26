using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

public class TableTaskTests : TaskRunner
{
    private static readonly Table Fruit = NewTable(
        "id:Integer name price:Decimal weight:Double",
        [1, "apple", 0.10m, 1.5],
        [2, "Banana", 0.20m, null],
        [3, null, null, 2.5],
        [4, "cherry", 0.20m, 0.5]);

    // --- filter

    [Theory]
    [InlineData("price", FilterOperator.Equals, "0.2", "2,4")]
    [InlineData("price", FilterOperator.NotEquals, "0.2", "1")]
    [InlineData("price", FilterOperator.LessThan, "0.2", "1")]
    [InlineData("price", FilterOperator.LessThanOrEqual, "0.2", "1,2,4")]
    [InlineData("id", FilterOperator.GreaterThan, "2", "3,4")]
    [InlineData("id", FilterOperator.GreaterThanOrEqual, "2", "2,3,4")]
    [InlineData("name", FilterOperator.Contains, "an", "2")]
    [InlineData("name", FilterOperator.StartsWith, "b", "")]
    [InlineData("name", FilterOperator.EndsWith, "e", "1")]
    [InlineData("name", FilterOperator.IsNull, null, "3")]
    [InlineData("name", FilterOperator.IsNotNull, null, "1,2,4")]
    public async Task Filter_keeps_matching_rows(string column, FilterOperator comparison, string? value, string ids)
    {
        var result = await Run<Table>("table.filter", new FilterInput(Fruit, [new FilterCondition(column, comparison, value)]));

        Assert.Equal(ids, string.Join(',', result.Rows.Select(r => r[0])));
        Assert.Equal(Fruit.Columns, result.Columns);
    }

    [Fact]
    public async Task Filter_combines_conditions()
    {
        FilterCondition[] conditions =
            [new("price", FilterOperator.Equals, 0.2), new("name", FilterOperator.Equals, "BANANA", IgnoreCase: true)];

        Assert.Equal(2, (await RunToLines("table.filter", new FilterInput(Fruit, conditions))).Length);
        Assert.Equal(3, (await RunToLines("table.filter", new FilterInput(Fruit, conditions, FilterMatch.Any))).Length);
    }

    [Theory]
    [InlineData("nope", FilterOperator.Equals, "1", "no column 'nope'")]
    [InlineData("id", FilterOperator.Equals, "many", "'many' can't be converted to Integer")]
    [InlineData("id", FilterOperator.Contains, "1", "only works on text")]
    [InlineData("name", FilterOperator.Equals, null, "IsNull")]
    [InlineData("name", FilterOperator.IsNull, "x", "can't have a value")]
    public async Task Filter_mistakes_are_explained(string column, FilterOperator comparison, string? value, string expected) =>
        Assert.Contains(expected, (await RunToError(
            "table.filter", new FilterInput(Fruit, [new FilterCondition(column, comparison, value)]))).Message);

    // --- sort

    [Fact]
    public async Task Sort_puts_nulls_first_and_keeps_ties_in_order()
    {
        Assert.Equal(
            [3L, 1L, 2L, 4L],
            (await Run<Table>("table.sort", new SortInput(Fruit, [new SortKey("price")]))).Rows.Select(r => r[0]));
        Assert.Equal(
            [2L, 4L, 1L, 3L],
            (await Run<Table>("table.sort", new SortInput(Fruit, [new SortKey("price", Descending: true)]))).Rows.Select(r => r[0]));
        Assert.Equal(
            [3L, 1L, 4L, 2L],
            (await Run<Table>("table.sort", new SortInput(Fruit, [new SortKey("price"), new SortKey("id", Descending: true)]))).Rows.Select(r => r[0]));
        Assert.Equal(
            [null, "apple", "Banana", "cherry"],
            (await Run<Table>("table.sort", new SortInput(Fruit, [new SortKey("name", IgnoreCase: true)]))).Rows.Select(r => r[1]));
    }

    // --- select

    [Fact]
    public async Task Select_renames_and_converts_in_place()
    {
        var table = NewTable("id when amount note", ["7", "12/31/2026", "1.50", "x"], [null, null, null, null]);

        var result = await Run<Table>("table.select", new SelectInput(
            table,
            [
                new SelectColumn("amount", Type: ColumnType.Decimal),
                new SelectColumn("WHEN", To: "Day", Type: ColumnType.Date, Format: "MM/dd/yyyy"),
                new SelectColumn("id", Type: ColumnType.Integer),
            ],
            KeepOthers: true));

        Assert.Equal(["id,Day,amount,note", "7,2026-12-31,1.50,x", "NULL,NULL,NULL,NULL"], Lines(result));
        Assert.Equal([ColumnType.Integer, ColumnType.Date, ColumnType.Decimal, ColumnType.Text], result.Columns.Select(c => c.Type));
    }

    [Fact]
    public async Task Select_can_guarantee_a_set_of_columns()
    {
        var input = new SelectInput(Fruit, [new SelectColumn("name"), new SelectColumn("color")]);

        Assert.Contains("'color'", (await RunToError("table.select", input)).Message);
        Assert.Equal("name,color", (await RunToLines("table.select", input with { Missing = MissingColumn.AddEmpty }))[0]);
    }

    [Theory]
    [InlineData("1,234", ColumnType.Integer)]
    [InlineData("1,234", ColumnType.Decimal)]
    [InlineData("1.5", ColumnType.Integer)]
    [InlineData("99999999999999999999", ColumnType.Integer)]
    [InlineData("01/02/2026", ColumnType.Date)]
    [InlineData("2026-02-30", ColumnType.DateTime)]
    [InlineData("yes", ColumnType.Boolean)]
    [InlineData("", ColumnType.Integer)]
    public async Task Select_refuses_to_guess(string text, ColumnType type)
    {
        var error = await RunToError(
            "table.select", new SelectInput(NewTable("a", [null], [text]), [new SelectColumn("a", Type: type)]));

        Assert.Contains("row 2, column 'a'", error.Message);
        Assert.Contains($"'{text}' can't be converted to {type}", error.Message);
    }

    [Theory]
    [InlineData("2026-01-02T03:04:05+02:00", "2026-01-02T01:04:05.0000000Z")]
    [InlineData("2026-01-02T03:04:05Z", "2026-01-02T03:04:05.0000000Z")]
    [InlineData("2026-01-02 03:04", "2026-01-02T03:04:00.0000000")]
    [InlineData("2026-01-02", "2026-01-02T00:00:00.0000000")]
    public async Task Times_do_not_depend_on_this_computers_time_zone(string text, string expected) =>
        Assert.Equal(expected, (await RunToLines(
            "table.select", new SelectInput(NewTable("a", [text]), [new SelectColumn("a", Type: ColumnType.DateTime)])))[1]);

    [Fact]
    public async Task Numbers_convert_only_without_loss()
    {
        var table = NewTable("a:Decimal", [3.0m]);
        SelectColumn[] toInteger = [new("a", Type: ColumnType.Integer)];

        Assert.Equal(["a", "3"], await RunToLines("table.select", new SelectInput(table, toInteger)));
        Assert.Contains("'3.5'", (await RunToError("table.select", new SelectInput(NewTable("a:Decimal", [3.5m]), toInteger))).Message);
        Assert.Contains("NaN", (await RunToError(
            "table.select", new SelectInput(NewTable("a:Double", [double.NaN]), [new SelectColumn("a", Type: ColumnType.Decimal)]))).Message);
    }

    // --- add column

    [Theory]
    [InlineData(ColumnOperation.Add, "5", ColumnType.Integer)]
    [InlineData(ColumnOperation.Subtract, "-3", ColumnType.Integer)]
    [InlineData(ColumnOperation.Multiply, "4", ColumnType.Integer)]
    [InlineData(ColumnOperation.Divide, "0.25", ColumnType.Decimal)]
    [InlineData(ColumnOperation.Concatenate, "14", ColumnType.Text)]
    [InlineData(ColumnOperation.FirstNotNull, "1", ColumnType.Integer)]
    public async Task New_column_is_calculated(ColumnOperation operation, string expected, ColumnType type)
    {
        var result = await Run<Table>("table.add-column", new AddColumnInput(
            NewTable("a:Integer b:Integer", [1, 4]), "c", operation, [new Operand("a"), new Operand("b")]));

        Assert.Equal($"1,4,{expected}", Lines(result)[1]);
        Assert.Equal(type, result.Columns[2].Type);
    }

    [Fact]
    public async Task Money_stays_exact_and_null_gives_null()
    {
        var result = await Run<Table>("table.add-column", new AddColumnInput(
            NewTable("a:Decimal b:Integer", [0.1m, 3], [null, 3]), "c", ColumnOperation.Multiply, [new Operand("a"), new Operand("b")]));

        Assert.Equal([0.3m, null], result.Rows.Select(r => r[2]));
    }

    [Theory]
    [InlineData(long.MaxValue, ColumnOperation.Add, 1)]
    [InlineData(1L, ColumnOperation.Divide, 0)]
    [InlineData(1.5, ColumnOperation.Divide, 0)]
    public async Task Impossible_arithmetic_fails_with_the_row(object value, ColumnOperation operation, int other)
    {
        var table = new Table([new Column("a", value is long ? ColumnType.Integer : ColumnType.Double)], [[null], [value]]);

        var error = await RunToError("table.add-column", new AddColumnInput(table, "c", operation, [new Operand("a"), new Operand(Value: other)]));

        Assert.Contains("row 2, column 'c'", error.Message);
    }

    [Fact]
    public async Task Calculation_mistakes_are_explained()
    {
        Assert.Contains("not on Text", (await RunToError(
            "table.add-column", new AddColumnInput(Fruit, "c", ColumnOperation.Add, [new Operand("id"), new Operand("name")]))).Message);
        Assert.Contains("either a column or a value", (await RunToError(
            "table.add-column", new AddColumnInput(Fruit, "c", ColumnOperation.Add, [new Operand("id", 1)]))).Message);
        Assert.Contains("named 'ID'", (await RunToError(
            "table.add-column", new AddColumnInput(Fruit, "ID", ColumnOperation.Add, [new Operand("id")]))).Message);
    }

    // --- join

    [Theory]
    [InlineData(JoinKind.Inner, "2,b,x;2,b,y")]
    [InlineData(JoinKind.Left, "1,a,NULL;2,b,x;2,b,y;NULL,n,NULL")]
    [InlineData(JoinKind.Right, "2,b,x;2,b,y;3,NULL,z;NULL,NULL,m")]
    [InlineData(JoinKind.Full, "1,a,NULL;2,b,x;2,b,y;NULL,n,NULL;3,NULL,z;NULL,NULL,m")]
    public async Task Join_returns_the_right_rows(JoinKind kind, string expected)
    {
        var left = NewTable("id:Integer name", [1, "a"], [2, "b"], [null, "n"]);
        var right = NewTable("key:Integer name", [2, "x"], [2, "y"], [3, "z"], [null, "m"]);

        var lines = await RunToLines("table.join", new JoinInput(left, right, [new JoinKey("id", "key")], kind));

        Assert.Equal("id,name,right_name", lines[0]);
        Assert.Equal(expected.Split(';'), lines[1..]);
    }

    [Fact]
    public async Task Join_can_find_rows_without_a_match()
    {
        var left = NewTable("id:Integer name", [1, "a"], [2, "b"], [null, "n"]);

        Assert.Equal(
            ["id,name", "1,a", "NULL,n"],
            await RunToLines("table.join", new JoinInput(left, NewTable("id:Integer", [2]), [new JoinKey("id")], JoinKind.Exclude)));
    }

    [Fact]
    public async Task Join_uses_every_key_and_can_ignore_case()
    {
        var left = NewTable("a b", ["x", "1"], ["x", "2"]);
        var right = NewTable("a b c", ["X", "2", "found"]);
        var input = new JoinInput(left, right, [new JoinKey("a"), new JoinKey("b")]);

        Assert.Single(await RunToLines("table.join", input));
        Assert.Equal(["a,b,c", "x,2,found"], await RunToLines("table.join", input with { IgnoreCase = true }));
    }

    [Fact]
    public async Task Join_does_not_match_different_types() =>
        Assert.Contains("table.select", (await RunToError("table.join", new JoinInput(
            Fruit, NewTable("id", ["1"]), [new JoinKey("id")]))).Message);

    // --- union

    [Fact]
    public async Task Union_matches_columns_by_name()
    {
        var first = NewTable("a b:Integer", ["x", 1]);
        var second = NewTable("B:Integer A", [1, "x"]);
        var third = NewTable("a c", ["y", "z"]);

        Assert.Equal(["a,b", "x,1", "x,1"], await RunToLines("table.union", new UnionInput(first, second)));
        Assert.Contains("Table 1 has a column 'b', but table 2 doesn't", (await RunToError("table.union", new UnionInput(first, third))).Message);
        Assert.Equal(
            ["a,b,c", "x,1,NULL", "y,NULL,z"],
            await RunToLines("table.union", new UnionInput(first, third, MissingColumn.AddEmpty)));
        Assert.Contains("table.select", (await RunToError("table.union", new UnionInput(first, NewTable("a b", ["x", "1"])))).Message);
    }

    // --- aggregate

    [Fact]
    public async Task Aggregate_works_out_every_function_and_leaves_out_nulls()
    {
        var table = NewTable(
            "shop item price:Decimal count:Integer", ["N", "a", 0.1m, 1], ["S", "b", 5m, 2], ["N", "a", 0.2m, 2], ["N", null, null, null]);

        var result = await Run<Table>("table.aggregate", new AggregateInput(
            table,
            ["shop"],
            [
                new Aggregation(AggregateFunction.Count),
                new Aggregation(AggregateFunction.Count, "item"),
                new Aggregation(AggregateFunction.CountDistinct, "item"),
                new Aggregation(AggregateFunction.Sum, "price", "Total"),
                new Aggregation(AggregateFunction.Average, "count"),
                new Aggregation(AggregateFunction.Min, "price"),
                new Aggregation(AggregateFunction.Max, "price"),
                new Aggregation(AggregateFunction.Concatenate, "item", Separator: "+"),
            ]));

        Assert.Equal(
            [
                "shop,Count,Count_item,CountDistinct_item,Total,Average_count,Min_price,Max_price,Concatenate_item",
                "N,3,2,1,0.3,1.5,0.1,0.2,a+a",
                "S,1,1,1,5,2,5,5,b",
            ],
            Lines(result));
    }

    [Fact]
    public async Task Aggregate_groups_nulls_together_and_can_ignore_case()
    {
        var table = NewTable("a", ["x"], [null], ["X"], [null]);
        var input = new AggregateInput(table, ["a"], [new Aggregation(AggregateFunction.Count)]);

        Assert.Equal(["a,Count", "x,1", "NULL,2", "X,1"], await RunToLines("table.aggregate", input));
        Assert.Equal(["a,Count", "x,2", "NULL,2"], await RunToLines("table.aggregate", input with { IgnoreCase = true }));
    }

    [Fact]
    public async Task Total_of_an_empty_table_is_one_row()
    {
        var empty = NewTable("a:Integer");

        Assert.Equal(["Count,Sum_a", "0,NULL"], await RunToLines("table.aggregate", new AggregateInput(
            empty, [], [new Aggregation(AggregateFunction.Count), new Aggregation(AggregateFunction.Sum, "a")])));
        Assert.Equal(["a,Count"], await RunToLines("table.aggregate", new AggregateInput(
            empty, ["a"], [new Aggregation(AggregateFunction.Count)])));
        Assert.Contains("only works on numbers", (await RunToError("table.aggregate", new AggregateInput(
            Fruit, [], [new Aggregation(AggregateFunction.Sum, "name")]))).Message);
    }

    // --- pivot

    [Fact]
    public async Task Pivot_turns_values_into_sorted_columns()
    {
        var table = NewTable(
            "shop month:Integer sales:Integer", ["N", 10, 5], ["N", 2, 1], ["S", 2, 7], ["N", 2, 3], ["S", null, 9]);

        Assert.Equal(
            ["shop,(none),2,10", "N,NULL,4,5", "S,9,7,NULL"],
            await RunToLines("table.pivot", new PivotInput(table, ["shop"], "month", "sales")));
        Assert.Equal(
            ["shop,(none),2,10", "N,0,2,1", "S,1,1,0"],
            await RunToLines("table.pivot", new PivotInput(table, ["shop"], "month", Function: AggregateFunction.Count)));
    }

    [Fact]
    public async Task Pivot_on_too_many_values_is_refused() =>
        Assert.Contains("1001 different values", (await RunToError("table.pivot", new PivotInput(
            new Table([new Column("id", ColumnType.Integer)], Enumerable.Range(0, 1001).Select(i => new object?[] { i })),
            [],
            "id",
            Function: AggregateFunction.Count))).Message);

    // --- expand list

    [Fact]
    public async Task List_items_become_rows()
    {
        var json = NewTable("id:Integer tags", [1, "[1, 2]"], [2, "[]"], [3, null]);
        var text = NewTable("id:Integer tags", [1, "a; b"]);
        var nested = NewTable("tags", ["""[{"a":1}, "x", null]"""]);

        Assert.Equal(
            ["id,tags", "1,1", "1,2", "2,NULL", "3,NULL"],
            await RunToLines("table.expand-list", new ExpandListInput(json, "tags", Type: ColumnType.Integer)));
        Assert.Equal(["id,tags", "1,a", "1,b"], await RunToLines("table.expand-list", new ExpandListInput(text, "tags", ";")));
        Assert.Equal(["tags", """{"a":1}""", "x", "NULL"], await RunToLines("table.expand-list", new ExpandListInput(nested, "tags")));
        Assert.Contains("row 1, column 'tags'", (await RunToError("table.expand-list", new ExpandListInput(text, "tags"))).Message);
    }

    [Fact]
    public async Task Input_table_is_never_changed()
    {
        var before = Lines(Fruit);

        await RunToLines("table.sort", new SortInput(Fruit, [new SortKey("price")]));
        await RunToLines("table.expand-list", new ExpandListInput(Fruit, "name", ","));
        await RunToLines("table.add-column", new AddColumnInput(Fruit, "c", ColumnOperation.Add, [new Operand("id")]));

        Assert.Equal(before, Lines(Fruit));
    }
}
