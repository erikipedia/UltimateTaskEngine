using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

/// <summary>Conditions with lists and other columns, set operations, child tables, and the options of the other table tasks.</summary>
public sealed class TableOptionTests : TaskRunner
{
    private static readonly Table Prices = NewTable(
        "id:Integer name other cost:Integer price:Decimal",
        [1, "apple", "app", 1, 1.0m],
        [2, "Banana", "an", 3, 2.5m],
        [3, null, "x", 2, null],
        [4, "cherry", null, 1, 4.0m]);

    private async Task<string> Ids(FilterCondition condition) =>
        string.Join(',', (await Run<Table>("table.filter", new FilterInput(Prices, [condition]))).Rows.Select(r => r[0]));

    // --- conditions

    [Fact]
    public async Task Conditions_take_lists()
    {
        Assert.Equal("1,4", await Ids(new("id", FilterOperator.In, Values: [1, "4", 9])));
        Assert.Equal("2,3", await Ids(new("id", FilterOperator.NotIn, Values: [1, 4])));
        Assert.Equal("1,4", await Ids(new("name", FilterOperator.NotIn, Values: ["Banana"])));
        Assert.Equal("", await Ids(new("name", FilterOperator.In, Values: ["BANANA"])));
        Assert.Equal("2", await Ids(new("name", FilterOperator.In, IgnoreCase: true, Values: ["BANANA"])));
        Assert.Equal("1", await Ids(new("price", FilterOperator.In, Values: [1])));
        Assert.Equal("", await Ids(new("id", FilterOperator.In, Values: [])));
        Assert.Equal("1,2,4", await Ids(new("name", FilterOperator.NotIn, Values: [])));
    }

    [Fact]
    public async Task Conditions_say_what_text_does_not_have()
    {
        Assert.Equal("1,4", await Ids(new("name", FilterOperator.NotContains, "an")));
        Assert.Equal("1,2,4", await Ids(new("name", FilterOperator.NotStartsWith, "b")));
        Assert.Equal("1,4", await Ids(new("name", FilterOperator.NotStartsWith, "b", IgnoreCase: true)));
        Assert.Equal("2,4", await Ids(new("name", FilterOperator.NotEndsWith, "e")));
    }

    [Fact]
    public async Task Conditions_compare_columns()
    {
        Assert.Equal("4", await Ids(new("price", FilterOperator.GreaterThan, OtherColumn: "cost")));
        Assert.Equal("1", await Ids(new("cost", FilterOperator.Equals, OtherColumn: "price")));
        Assert.Equal("1", await Ids(new("name", FilterOperator.StartsWith, OtherColumn: "other")));
        Assert.Equal("", await Ids(new("name", FilterOperator.NotContains, OtherColumn: "other")));
        Assert.Equal("1,2", await Ids(new("name", FilterOperator.Contains, OtherColumn: "other")));
    }

    [Fact]
    public async Task Mistakes_in_conditions_are_explained()
    {
        async Task Fails(string expected, FilterCondition condition) =>
            Assert.Contains(expected, (await RunToError("table.filter", new FilterInput(Prices, [condition]))).Message);

        await Fails("needs a list of values", new("id", FilterOperator.In, 1));
        await Fails("needs a list of values", new("id", FilterOperator.NotIn));
        await Fails("only works with In and NotIn", new("id", FilterOperator.Equals, Values: [1]));
        await Fails("To find nulls, use IsNull", new("id", FilterOperator.NotIn, Values: [1, null]));
        await Fails("'many' can't be converted", new("id", FilterOperator.In, Values: ["many"]));
        await Fails("both a value and another column", new("id", FilterOperator.Equals, 1, OtherColumn: "cost"));
        await Fails("can't have a value", new("id", FilterOperator.IsNull, OtherColumn: "cost"));
        await Fails("The condition on column 'id'", new("id", FilterOperator.Equals, OtherColumn: "name"));
        await Fails("column 'cost' holds Integer", new("name", FilterOperator.Contains, OtherColumn: "cost"));
        await Fails("no column 'nope'", new("id", FilterOperator.Equals, OtherColumn: "nope"));
    }

    // --- has-rows

    [Fact]
    public async Task Has_rows_answers_yes_or_no()
    {
        async Task<bool> Ask(HasRowsInput input) => await Run<bool>("table.has-rows", input);
        FilterCondition[] cheap = [new("cost", FilterOperator.Equals, 1)];

        Assert.True(await Ask(new(Prices)));
        Assert.False(await Ask(new(NewTable("a"))));
        Assert.True(await Ask(new(NewTable("a"), AtLeast: 0, AtMost: 0)));
        Assert.True(await Ask(new(Prices, cheap, AtLeast: 2)));
        Assert.False(await Ask(new(Prices, cheap, AtLeast: 3)));
        Assert.False(await Ask(new(Prices, cheap, AtMost: 1)));
        Assert.True(await Ask(new(Prices, Formula: "price > limit", Values: new Dictionary<string, object?> { ["limit"] = 3 })));
        Assert.False(await Ask(new(Prices, Formula: "price > 4")));
        Assert.Contains("at least 2 and at most 1", (await RunToError("table.has-rows", new HasRowsInput(Prices, AtLeast: 2, AtMost: 1))).Message);
        Assert.Contains("either conditions or a formula", (await RunToError("table.has-rows", new HasRowsInput(Prices, cheap, Formula: "true"))).Message);
        Assert.Contains("only for a formula", (await RunToError(
            "table.has-rows", new HasRowsInput(Prices, Values: new Dictionary<string, object?>()))).Message);
    }

    [Theory]
    [InlineData("a\n1\n", "1 rows")]
    [InlineData("a\n", null)]
    public async Task Has_rows_decides_whether_a_step_runs(string csv, string? expected)
    {
        var pipeline = Fixture.Engine.CreatePipeline(PipelineJson.Parse("""
            {
              "name": "when",
              "steps": [
                { "id": "csv", "task": "table.from-csv", "input": { "fields": { "text": { "from": "$input.csv" } } } },
                { "id": "any", "task": "table.has-rows", "input": { "fields": { "table": { "from": "csv" } } } },
                { "id": "text", "task": "text.template", "when": { "from": "any" }, "input": { "fields": {
                    "template": { "value": "{{n}} rows" }, "values": { "fields": { "n": { "from": "csv.Rows.Count" } } } } } }
              ],
              "output": "text"
            }
            """));

        var result = await Fixture.Engine.Submit(pipeline, new Dictionary<string, object?> { ["csv"] = csv }).Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(TaskRunState.Succeeded, result.State);
        Assert.Equal(expected, result.Output);
    }

    // --- distinct, difference and union

    [Fact]
    public async Task Distinct_keeps_the_first_of_each()
    {
        var table = NewTable("a b:Integer", ["x", 1], ["X", 1], ["x", 1], [null, 2], [null, 2], ["x", 3]);

        Assert.Equal(["a,b", "x,1", "X,1", "NULL,2", "x,3"], await RunToLines("table.distinct", new DistinctInput(table)));
        Assert.Equal(["a,b", "x,1", "NULL,2", "x,3"], await RunToLines("table.distinct", new DistinctInput(table, IgnoreCase: true)));
        Assert.Equal(["a,b", "x,1", "X,1", "NULL,2"], await RunToLines("table.distinct", new DistinctInput(table, ["A"])));
        Assert.Equal(["a"], await RunToLines("table.distinct", new DistinctInput(NewTable("a"))));
        Assert.Contains("at least one column", (await RunToError("table.distinct", new DistinctInput(table, []))).Message);
    }

    [Fact]
    public async Task Difference_compares_whole_rows()
    {
        var first = NewTable("a b:Integer", ["x", 1], ["y", null], ["y", 2], ["Z", 3], ["Z", 3]);
        var second = NewTable("B:Integer A", [1, "x"], [null, "y"], [3, "z"]);

        Assert.Equal(["a,b", "y,2", "Z,3", "Z,3"], await RunToLines("table.difference", new DifferenceInput(first, second)));
        Assert.Equal(["a,b", "y,2"], await RunToLines("table.difference", new DifferenceInput(first, second, IgnoreCase: true)));
        Assert.Contains("Only the first table has a column 'b'", (await RunToError(
            "table.difference", new DifferenceInput(first, NewTable("a")))).Message);
        Assert.Contains("Integer in the first table and Text in the second", (await RunToError(
            "table.difference", new DifferenceInput(first, NewTable("a b")))).Message);
    }

    [Fact]
    public async Task Union_takes_a_list_of_tables()
    {
        var (one, two, three) = (NewTable("a", ["1"]), NewTable("b a", ["x", "2"]), NewTable("a", ["3"]));

        Assert.Equal(["a", "1", "3", "1"], await RunToLines("table.union", new UnionInput(Tables: [one, three, one])));
        Assert.Equal(["a", "1"], await RunToLines("table.union", new UnionInput(Tables: [one])));
        Assert.Equal(
            ["a,b", "1,NULL", "2,x", "3,NULL"],
            await RunToLines("table.union", new UnionInput(Missing: MissingColumn.AddEmpty, Tables: [one, two, three])));
        Assert.Contains("Table 2 has a column 'b', but table 1 doesn't", (await RunToError("table.union", new UnionInput(Tables: [one, two, three]))).Message);
        Assert.Contains("Text in table 1 and Integer in table 2", (await RunToError(
            "table.union", new UnionInput(Tables: [one, NewTable("a:Integer")]))).Message);
        Assert.Contains("list of tables is empty", (await RunToError("table.union", new UnionInput(Tables: []))).Message);
        Assert.Contains("either first and second, or a list", (await RunToError("table.union", new UnionInput(one))).Message);
        Assert.Contains("either first and second, or a list", (await RunToError("table.union", new UnionInput(one, two, Tables: [one]))).Message);
    }

    [Fact]
    public async Task Union_combines_what_a_for_each_step_made()
    {
        var pipeline = Fixture.Engine.CreatePipeline(PipelineJson.Parse("""
            {
              "name": "files",
              "steps": [
                { "id": "parsed", "task": "table.from-csv", "forEach": { "from": "$input.texts" },
                  "input": { "fields": { "text": { "from": "$item" } } } },
                { "id": "all", "task": "table.union", "input": { "fields": { "tables": { "from": "parsed" } } } }
              ],
              "output": "all"
            }
            """));
        var input = new Dictionary<string, object?> { ["texts"] = new[] { "a\n1\n", "a\n2\n3\n" } };

        var result = await Fixture.Engine.Submit(pipeline, input).Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(["a", "1", "2", "3"], Lines(result.GetOutput<Table>()));
    }

    // --- children and expand-list

    [Fact]
    public async Task Children_makes_a_row_per_object()
    {
        var orders = NewTable(
            "id:Integer lines note",
            [1, """[{"sku":"a","qty":2,"size":{"w":1.5}},{"sku":"b"}]""", "n"],
            [2, "[]", "n"],
            [3, null, "n"],
            [4, "null", "n"],
            [5, """ [{"qty":"7"}] """, "n"]);
        var input = new ChildrenInput(
            orders, "lines", ["ID"],
            [new JsonField("sku"), new JsonField("qty", Type: ColumnType.Integer), new JsonField("width", "size.w", ColumnType.Decimal)],
            "line");

        Assert.Equal(["id,line,sku,qty,width", "1,1,a,2,1.5", "1,2,b,NULL,NULL", "5,1,NULL,7,NULL"], await RunToLines("table.children", input));
        Assert.Equal(["sku", "a", "b", "NULL"], await RunToLines("table.children", input with { Keys = [], Fields = [new JsonField("sku")], PositionColumn = null }));
    }

    [Theory]
    [InlineData("""[{"qty":1},{"qty":"many"}]""", "In row 2, column 'lines', item 2")]
    [InlineData("""[{"qty":1},5]""", "item 2: it isn't an object")]
    [InlineData("""{"qty":1}""", "isn't a JSON list")]
    [InlineData("[{", "In row 2, column 'lines'")]
    public async Task Children_that_do_not_fit_are_errors(string list, string expected) =>
        Assert.Contains(expected, (await RunToError("table.children", new ChildrenInput(
            NewTable("lines", ["[]"], [list]), "lines", [], [new JsonField("qty", Type: ColumnType.Integer)]))).Message);

    [Fact]
    public async Task Children_need_a_text_column_and_fields()
    {
        Assert.Contains("holds Integer", (await RunToError("table.children", new ChildrenInput(Prices, "id", [], [new JsonField("a")]))).Message);
        Assert.Contains("at least one field", (await RunToError("table.children", new ChildrenInput(Prices, "name", [], []))).Message);
    }

    [Fact]
    public async Task Expand_list_can_number_the_items() =>
        Assert.Equal(
            ["id,tags,n", "1,a,1", "1,b,2", "2,NULL,NULL"],
            await RunToLines("table.expand-list", new ExpandListInput(
                NewTable("id tags", ["1", "a;b"], ["2", null]), "tags", ";", PositionColumn: "n")));

    // --- select, add-column, round

    [Fact]
    public async Task Select_changes_columns_in_place_and_drops_others()
    {
        var table = NewTable("a b c d", ["1", "2", "3", "4"]);
        SelectColumn[] renamed = [new("c", To: "x", Type: ColumnType.Integer), new("a")];

        Assert.Equal(["a,b,x,d", "1,2,3,4"], await RunToLines("table.select", new SelectInput(table, renamed, KeepOthers: true)));
        Assert.Equal(["x,a", "3,1"], await RunToLines("table.select", new SelectInput(table, renamed)));
        Assert.Equal(["a,c", "1,3"], await RunToLines("table.select", new SelectInput(table, Drop: ["B", "d"])));
        Assert.Equal(["a,x,d", "1,3,4"], await RunToLines("table.select", new SelectInput(table, renamed, Drop: ["b"])));
        Assert.Equal(["a,b,c,d,e", "1,2,3,4,NULL"], await RunToLines(
            "table.select", new SelectInput(table, [new("e")], KeepOthers: true, MissingColumn.AddEmpty)));
        Assert.Contains("'a' is both selected and dropped", (await RunToError("table.select", new SelectInput(table, renamed, Drop: ["a"]))).Message);
        Assert.Contains("no column 'z'", (await RunToError("table.select", new SelectInput(table, Drop: ["z"]))).Message);
        Assert.Contains("Name the columns", (await RunToError("table.select", new SelectInput(table))).Message);
    }

    [Fact]
    public async Task Concatenating_with_a_separator_skips_what_is_empty()
    {
        var table = NewTable("a b c:Integer", ["x", "y", 1], ["x", null, 2], ["", null, null]);
        var input = new AddColumnInput(table, "all", ColumnOperation.Concatenate, [new("a"), new("b"), new("c")], ", ");

        Assert.Equal(["x, y, 1", "x, 2", ""], (await Run<Table>("table.add-column", input)).Rows.Select(r => r[3]));
        Assert.Equal(["xy1", "x2", ""], (await Run<Table>("table.add-column", input with { Separator = null })).Rows.Select(r => r[3]));
        Assert.Contains("only works with Concatenate", (await RunToError(
            "table.add-column", input with { Operation = ColumnOperation.Add })).Message);
    }

    [Fact]
    public async Task Round_without_columns_rounds_all_that_have_decimals() =>
        Assert.Equal(
            ["a,b,c,d", "1.3,2.3,3,1.26"],
            await RunToLines("table.round", new RoundInput(NewTable("a:Decimal b:Double c:Integer d", [1.26m, 2.26, 3, "1.26"]), Decimals: 1)));

    // --- join and compare

    [Fact]
    public async Task Join_can_return_left_rows_with_a_match()
    {
        var (left, right) = (NewTable("id a", ["1", "x"], ["2", "y"], ["1", "z"], [null, "n"]), NewTable("id b", ["1", "p"], ["1", "q"], [null, "r"]));

        Assert.Equal(["id,a", "1,x", "1,z"], await RunToLines("table.join", new JoinInput(left, right, [new("id")], JoinKind.Exists)));
        Assert.Equal(["id,a", "2,y", "NULL,n"], await RunToLines("table.join", new JoinInput(left, right, [new("id")], JoinKind.Exclude)));
    }

    [Fact]
    public async Task Join_can_take_the_first_match_or_refuse_several()
    {
        var (left, right) = (NewTable("id a", ["1", "x"], ["2", "y"], ["1", "z"]), NewTable("id b", ["1", "p"], ["1", "q"], ["3", "r"]));
        var input = new JoinInput(left, right, [new("id")], JoinKind.Full, Several: SeveralMatches.First);

        var full = await RunToLines("table.join", input);
        Assert.Equal(4, full.Length - 1);
        Assert.Contains("1,x,p", full);
        Assert.Contains("1,z,p", full);
        Assert.DoesNotContain(full, line => line.EndsWith(",q", StringComparison.Ordinal));
        Assert.Contains("2 rows of the right table match id '1'", (await RunToError("table.join", input with { Several = SeveralMatches.Fail })).Message);
        Assert.Equal(
            ["id,a,b", "2,y,NULL"],
            await RunToLines("table.join", input with { Left = NewTable("id a", ["2", "y"]), Kind = JoinKind.Left, Several = SeveralMatches.Fail }));
        Assert.Contains("Unknown choice", (await RunToError("table.join", input with { Several = (SeveralMatches)9 })).Message);
    }

    [Fact]
    public async Task Compare_names_the_changed_columns_and_can_ignore_some()
    {
        var before = NewTable("id price status seen", ["1", "5", "new", "a"], ["2", "6", "new", "a"], ["3", "7", "new", "a"], ["4", "8", "new", "a"]);
        var after = NewTable("id price status seen", ["1", "5", "new", "b"], ["2", "9", "old", "b"], ["3", "7", null, "a"], ["5", "1", "new", "b"]);
        var input = new CompareInput(before, after, ["id"], ["SEEN"], "What");

        Assert.Equal(
            [
                "Change,What,id,price,Old_price,status,Old_status,seen,Old_seen",
                "Changed,price, status,2,9,6,old,new,b,a",
                "Changed,status,3,7,7,NULL,new,a,a",
                "Added,NULL,5,1,NULL,new,NULL,b,NULL",
                "Removed,NULL,4,NULL,8,NULL,new,NULL,a",
            ],
            await RunToLines("table.compare", input));
        Assert.Equal(5, (await RunToLines("table.compare", input with { Ignore = null, ChangesColumn = null })).Length - 1);
        Assert.Contains("key column can't be ignored", (await RunToError("table.compare", input with { Ignore = ["id"] })).Message);
        Assert.Contains("no column 'nope'", (await RunToError("table.compare", input with { Ignore = ["nope"] })).Message);
    }

    // --- CSV

    [Fact]
    public async Task Csv_can_quote_every_field()
    {
        var table = NewTable("a b:Integer", ["x\"y", 1], [null, null]);

        Assert.Equal(
            ["\"a\",\"b\"", "\"x\"\"y\",\"1\"", "\"\",\"\""],
            (await Run<string>("table.to-csv", new ToCsvInput(table, QuoteAll: true))).Split("\r\n", StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task Csv_can_keep_text_from_running_as_a_formula()
    {
        var table = NewTable("=a b:Integer", ["=1+1", -1], ["+1", 2], ["-1", 3], ["@x", 4], ["a=b", 5]);

        Assert.Equal(
            ["'=a,b", "'=1+1,-1", "'+1,2", "'-1,3", "'@x,4", "a=b,5"],
            (await Run<string>("table.to-csv", new ToCsvInput(table, SafeForSpreadsheets: true))).Split("\r\n", StringSplitOptions.RemoveEmptyEntries));
        Assert.StartsWith("=a,b", await Run<string>("table.to-csv", new ToCsvInput(table)));
    }
}
