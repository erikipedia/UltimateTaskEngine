using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

/// <summary>Steps that run their task once for each item of a list.</summary>
public sealed class ForEachTests : TaskRunner
{
    private const string Sales = "region,name\nNorth,Ann\nSouth,Bo\nnorth,Cy\nNorth,Di\n";

    [Fact]
    public async Task Each_item_runs_and_the_outputs_keep_the_items_order()
    {
        var pipeline = Fixture.Engine.CreatePipeline(new PipelineBuilder("words")
            .Step("count", "toy.word-count", StepInput.Item)
            .ForEach(StepInput.Value(new[] { "one two", "three four five", "", "six" }))
            .Returns("count")
            .Build());

        var result = await Fixture.Engine.Submit(pipeline).Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal([2, 3, 0, 1], result.GetOutput<IReadOnlyList<int>>());
        var items = ItemLines("count");
        Assert.Equal(4, items.Count(l => l.Contains("-> Succeeded", StringComparison.Ordinal)));
        Assert.Contains(items, l => l.Contains("step count[3] of", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Json_lists_and_items_are_read_as_the_types_needed()
    {
        var pipeline = Fixture.Engine.CreatePipeline(PipelineJson.Parse("""
            {
              "name": "json",
              "steps": [
                { "id": "count", "task": "toy.word-count", "forEach": { "value": ["a b", "c"] }, "input": { "from": "$item" } },
                { "id": "named", "task": "toy.word-count", "forEach": { "from": "$input" }, "parallel": 2, "input": { "from": "$item.text" } }
              ],
              "output": "named"
            }
            """));

        var result = await Fixture.Engine.Submit(pipeline, System.Text.Json.JsonSerializer.SerializeToElement(new[] { new { Text = "x y z" }, new { Text = "w" } }))
            .Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(TaskRunState.Succeeded, result.State);
        Assert.Equal([3, 1], result.GetOutput<IReadOnlyList<int>>());
    }

    [Fact]
    public async Task A_table_split_into_groups_runs_once_per_group()
    {
        var pipeline = Fixture.Engine.CreatePipeline(PipelineJson.Parse("""
            {
              "name": "per-region",
              "steps": [
                { "id": "sales", "task": "table.from-csv", "input": { "fields": { "text": { "from": "$input" } } } },
                { "id": "regions", "task": "table.split", "input": { "fields": {
                    "table": { "from": "sales" }, "groupBy": { "value": ["region"] }, "ignoreCase": { "value": true } } } },
                { "id": "report", "task": "text.template", "forEach": { "from": "regions" }, "input": { "fields": {
                    "template": { "value": "{{region}}:{% for row in rows %} {{row.name}}{% endfor %}" },
                    "values": { "from": "$item.key" },
                    "table": { "from": "$item.rows" } } } }
              ],
              "output": "report"
            }
            """));

        var result = await Fixture.Engine.Submit(pipeline, Sales).Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(["North: Ann Cy Di", "South: Bo"], result.GetOutput<IReadOnlyList<string>>());
    }

    [Fact]
    public async Task Split_groups_and_rows_have_values_by_column_name()
    {
        var table = NewTable("region shop total:Integer", ["N", "a", 1L], ["S", "b", 2L], ["N", null, 3L], ["n", "d", 4L]);

        var groups = await Run<IReadOnlyList<TableGroup>>("table.split", new SplitInput(table, ["REGION"]));
        var rows = await Run<IReadOnlyList<IReadOnlyDictionary<string, object?>>>("table.rows", new RowsInput(table));

        Assert.Equal(["N", "S", "n"], groups.Select(g => g.Key["region"]));
        Assert.Equal(["region,shop,total", "N,a,1", "N,NULL,3"], Lines(groups[0].Rows));
        Assert.Equal(2, (await Run<IReadOnlyList<TableGroup>>("table.split", new SplitInput(table, ["region"], IgnoreCase: true))).Count);
        Assert.Equal(4, rows.Count);
        Assert.Equal((object?)3L, rows[2]["TOTAL"]);
        Assert.Null(rows[2]["shop"]);
        Assert.Contains("group by", (await RunToError("table.split", new SplitInput(table, []))).Message);
        Assert.Contains("no column 'nope'", (await RunToError("table.split", new SplitInput(table, ["nope"]))).Message);
    }

    [Fact]
    public async Task Each_row_can_fill_a_template()
    {
        var pipeline = Fixture.Engine.CreatePipeline(new PipelineBuilder("letters")
            .Step("sales", "table.from-csv", StepInput.Fields(("text", StepInput.Pipeline)))
            .Step("rows", "table.rows", StepInput.Fields(("table", StepInput.From("sales"))))
            .Step("letter", "text.template", StepInput.Fields(
                ("template", StepInput.Value("Dear {{name}} ({{region}})")),
                ("values", StepInput.Item)))
            .ForEach(StepInput.From("rows"), parallel: 3)
            .Returns("letter")
            .Build());

        var result = await Fixture.Engine.Submit(pipeline, Sales).Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(["Dear Ann (North)", "Dear Bo (South)", "Dear Cy (north)", "Dear Di (North)"], result.GetOutput<IReadOnlyList<string>>());
    }

    [Fact]
    public async Task A_step_can_use_what_an_earlier_one_made_for_the_same_item()
    {
        var pipeline = Fixture.Engine.CreatePipeline(PipelineJson.Parse("""
            {
              "name": "per-region",
              "steps": [
                { "id": "sales", "task": "table.from-csv", "input": { "fields": { "text": { "from": "$input" } } } },
                { "id": "regions", "task": "table.split", "input": { "fields": {
                    "table": { "from": "sales" }, "groupBy": { "value": ["region"] }, "ignoreCase": { "value": true } } } },
                { "id": "body", "task": "text.template", "forEach": { "from": "regions" }, "parallel": 2, "input": { "fields": {
                    "template": { "value": "{% for row in rows %}{{row.name}} {% endfor %}" },
                    "table": { "from": "$item.rows" } } } },
                { "id": "words", "task": "toy.word-count", "forEach": { "from": "Regions" }, "input": { "from": "$matching.body" } },
                { "id": "letter", "task": "text.template", "forEach": { "from": "regions" }, "parallel": 2, "input": { "fields": {
                    "template": { "value": "{{region}} ({{count}}): {{body}}" },
                    "values": { "fields": {
                        "region": { "from": "$item.key.region" }, "count": { "from": "$matching.words" }, "body": { "from": "$Matching.Body" } } } } } }
              ],
              "output": "letter"
            }
            """));

        var result = await Fixture.Engine.Submit(pipeline, Sales).Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(["North (3): Ann Cy Di", "South (1): Bo"], result.GetOutput<IReadOnlyList<string>>().Select(l => l.TrimEnd()));
    }

    [Fact]
    public async Task Looping_over_another_loops_outputs_counts_as_the_same_list()
    {
        var pipeline = Fixture.Engine.CreatePipeline(new PipelineBuilder("chain")
            .Step("text", "text.template", StepInput.Fields(("template", StepInput.Value("{{name}} x")), ("values", StepInput.Fields(("name", StepInput.Item)))))
            .ForEach(StepInput.Value(new[] { "N", "S" }))
            .Step("count", "toy.word-count", StepInput.Item).ForEach(StepInput.From("text"))
            .Step("last", "text.template", StepInput.Fields(
                ("template", StepInput.Value("{{a}} {{b}}")),
                ("values", StepInput.Fields(("a", StepInput.Item), ("b", StepInput.From("$matching.text"))))))
            .ForEach(StepInput.From("count"))
            .Returns("last")
            .Build());

        var result = await Fixture.Engine.Submit(pipeline).Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(["2 N x", "2 S x"], result.GetOutput<IReadOnlyList<string>>());
    }

    [Theory]
    [InlineData("$matching.other", "go through the same list")]
    [InlineData("$matching.whole", "needs step 'whole' to have a 'forEach' too")]
    [InlineData("$matching.nope", "there is no step 'nope'")]
    [InlineData("$matching", "needs a step's id after it")]
    [InlineData("$matching.count.length", "has no member 'length'")]
    [InlineData("$matching.count", "System.String is needed, but '$matching.count' is System.Int32")]
    [InlineData("$matching.last", "wait for each other in a circle")]
    public void Mistakes_in_matching_are_found_when_the_pipeline_is_created(string source, string explanation)
    {
        var list = StepInput.From("$input.names");
        var error = Assert.Throws<PipelineDefinitionException>(() => Fixture.Engine.CreatePipeline(new PipelineBuilder("wrong")
            .Step("count", "toy.word-count", StepInput.Item).ForEach(list)
            .Step("other", "toy.word-count", StepInput.Item).ForEach(StepInput.From("$input.towns"))
            .Step("whole", "toy.word-count", StepInput.Value("a b"))
            .Step("last", source == "$matching.last" ? "text.template" : "toy.word-count", source == "$matching.last"
                ? StepInput.Fields(("template", StepInput.Value("x")), ("values", StepInput.Fields(("x", StepInput.From(source)))))
                : StepInput.From(source)).ForEach(StepInput.From("$INPUT.Names"))
            .Build()));

        Assert.Contains(explanation, error.Message);
    }

    [Fact]
    public void Matching_only_makes_sense_for_an_item()
    {
        var error = Assert.Throws<PipelineDefinitionException>(() => Fixture.Engine.CreatePipeline(new PipelineBuilder("wrong")
            .Step("count", "toy.word-count", StepInput.Item).ForEach(StepInput.Value(new[] { "a" }))
            .Step("one", "toy.word-count", StepInput.From("$matching.count"))
            .Step("list", "toy.word-count", StepInput.Item).ForEach(StepInput.From("$matching.count"))
            .Step("condition", "toy.word-count", StepInput.Item).ForEach(StepInput.Value(new[] { "a" })).When(StepInput.From("$matching.count"))
            .Build()));

        Assert.Contains("In step 'one': '$matching.count' can only be used in the input of a step with 'forEach'.", error.Message);
        Assert.Contains("In step 'list', 'forEach': the list must come from 'from' or 'value', and not from '$matching'.", error.Message);
        Assert.Contains("In step 'condition', condition 'when': '$matching.count' can only be used", error.Message);
    }

    [Fact]
    public async Task A_column_named_like_a_dictionarys_property_is_the_column()
    {
        var pipeline = Fixture.Engine.CreatePipeline(new PipelineBuilder("columns")
            .Step("rows", "table.rows", StepInput.Fields(("table", StepInput.Value(NewTable("count keys", ["seven", "k"])))))
            .Step("text", "text.template", StepInput.Fields(
                ("template", StepInput.Value("{{a}} {{b}}")),
                ("values", StepInput.Fields(("a", StepInput.From("$item.count")), ("b", StepInput.From("$item.Keys"))))))
            .ForEach(StepInput.From("rows"))
            .Returns("text")
            .Build());

        var result = await Fixture.Engine.Submit(pipeline).Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(["seven k"], result.GetOutput<IReadOnlyList<string>>());
    }

    [Fact]
    public async Task A_failed_item_cancels_the_rest_and_fails_the_step()
    {
        var pipeline = Fixture.Engine.CreatePipeline(new PipelineBuilder("failing")
            .Step("throw", "toy.throw", StepInput.Item)
            .ForEach(StepInput.Value(new[] { "first", "second", "third" }))
            .Step("after", "toy.word-count", StepInput.Value("never runs"), "throw")
            .Build());

        var handle = Fixture.Engine.Submit(pipeline);
        var result = await handle.Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(TaskRunState.Failed, result.State);
        var step = Assert.IsType<PipelineStepException>(result.Error);
        var item = Assert.IsType<ForEachItemException>(step.InnerException);
        Assert.Equal(("throw", 0, TaskRunState.Failed), (item.StepId, item.Index, item.State));
        Assert.Equal("Item 0 of 3 in step 'throw' ended as Failed.", item.Message);
        Assert.Equal("first", Assert.IsType<InvalidDataException>(item.InnerException).Message);
        Assert.Equal(TaskRunState.Failed, handle.Steps["throw"].State);
        Assert.Equal(TaskRunState.Cancelled, handle.Steps["after"].State);

        // One at a time, so the other two never started.
        var items = ItemLines("throw");
        Assert.Equal(2, items.Count(l => l.Contains("Created -> Cancelled", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Parallel_limits_how_many_items_run_at_once()
    {
        var pipeline = Fixture.Engine.CreatePipeline(new PipelineBuilder("gates")
            .Step("wait", "toy.gate")
            .ForEach(StepInput.Value(Enumerable.Range(0, 5).ToArray()), parallel: 2)
            .Returns("wait")
            .Build());

        var handle = Fixture.Engine.Submit(pipeline);
        Assert.True(await Fixture.Gate.Started.WaitAsync(EngineFixture.Limit));
        Assert.True(await Fixture.Gate.Started.WaitAsync(EngineFixture.Limit));
        Assert.False(await Fixture.Gate.Started.WaitAsync(TimeSpan.FromMilliseconds(300)));
        Fixture.Gate.Open.SetResult();
        var result = await handle.Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(5, result.GetOutput<IReadOnlyList<None>>().Count);
    }

    [Fact]
    public async Task Cancelling_the_pipeline_cancels_the_items()
    {
        var pipeline = Fixture.Engine.CreatePipeline(new PipelineBuilder("cancel")
            .Step("wait", "toy.gate")
            .ForEach(StepInput.Value(new[] { 1, 2, 3 }))
            .Build());

        var handle = Fixture.Engine.Submit(pipeline);
        Assert.True(await Fixture.Gate.Started.WaitAsync(EngineFixture.Limit));
        handle.Cancel();
        var result = await handle.Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(TaskRunState.Cancelled, result.State);
        Assert.Equal(TaskRunState.Cancelled, handle.Steps["wait"].State);
        Assert.Equal(3, ItemLines("wait").Count(l => l.Contains("-> Cancelled", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task An_empty_list_succeeds_and_a_missing_one_fails()
    {
        var pipeline = Fixture.Engine.CreatePipeline(new PipelineBuilder("lists")
            .Step("count", "toy.word-count", StepInput.Item)
            .ForEach(StepInput.Pipeline)
            .Returns("count")
            .Build());

        var empty = await Fixture.Engine.Submit(pipeline, Array.Empty<string>()).Completion.WaitAsync(EngineFixture.Limit);
        var missing = await Fixture.Engine.Submit(pipeline, null).Completion.WaitAsync(EngineFixture.Limit);
        var text = await Fixture.Engine.Submit(pipeline, "not a list").Completion.WaitAsync(EngineFixture.Limit);
        var wrong = await Fixture.Engine.Submit(pipeline, new[] { 1, 2 }).Completion.WaitAsync(EngineFixture.Limit);

        Assert.Empty(empty.GetOutput<IReadOnlyList<int>>());
        Assert.Equal(TaskRunState.Failed, missing.State);
        Assert.Contains("the list is null", missing.Error!.InnerException!.Message);
        Assert.Contains("it's text", text.Error!.InnerException!.Message);

        // Items whose type is only known when running are checked one by one.
        Assert.Equal(TaskRunState.Failed, wrong.State);
        Assert.IsType<ForEachItemException>(wrong.Error!.InnerException);
    }

    [Fact]
    public async Task A_list_longer_than_allowed_fails_before_any_item_runs()
    {
        await using var fixture = new EngineFixture(engine => engine.Options.MaxForEachItems = 2);
        fixture.Engine.Start();
        var pipeline = fixture.Engine.CreatePipeline(new PipelineBuilder("long")
            .Step("count", "toy.word-count", StepInput.Item)
            .ForEach(StepInput.Pipeline)
            .Returns("count")
            .Build());

        var ok = await fixture.Engine.Submit(pipeline, new[] { "a", "b" }).Completion.WaitAsync(EngineFixture.Limit);
        var tooLong = await fixture.Engine.Submit(pipeline, new[] { "a", "b", "c" }).Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(TaskRunState.Succeeded, ok.State);
        Assert.Contains("3 items, but at most 2", tooLong.Error!.InnerException!.Message);
        Assert.DoesNotContain(fixture.Log.Entries, e => e.Message.Contains("count[2]", StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(() => new EngineFixture(engine => engine.Options.MaxForEachItems = 0));
    }

    [Fact]
    public void Mistakes_are_found_when_the_pipeline_is_created()
    {
        var error = Assert.Throws<PipelineDefinitionException>(() => Fixture.Engine.CreatePipeline(new PipelineBuilder("bad")
            .Step("outside", "toy.word-count", StepInput.Item)
            .Step("numbers", "toy.word-count", StepInput.Item)
            .ForEach(StepInput.Value(new[] { 1, 2 }))
            .Step("text", "toy.word-count", StepInput.Item)
            .ForEach(StepInput.Value("abc"))
            .Step("member", "toy.word-count", StepInput.From("$item.nope"))
            .ForEach(StepInput.Value(new[] { "a" }))
            .Step("condition", "toy.word-count", StepInput.Item)
            .ForEach(StepInput.Value(new[] { "a" }))
            .When(StepInput.From("$item"))
            .Step("uses", "toy.word-count", StepInput.From("numbers"))
            .Step("parallel", "toy.word-count", StepInput.Item)
            .ForEach(StepInput.Value(new[] { "a" }), parallel: 0)
            .Build()));

        Assert.Contains("In step 'outside': '$item' can only be used in the input of a step with 'forEach'.", error.Errors);
        Assert.Contains("In step 'numbers': System.String is needed, but the items are System.Int32.", error.Errors);
        Assert.Contains("In step 'text', 'forEach': a list is needed, but it's System.String.", error.Errors);
        Assert.Contains(error.Errors, e => e.StartsWith("In step 'member':", StringComparison.Ordinal) && e.Contains("nope", StringComparison.Ordinal));
        Assert.Contains("In step 'condition', condition 'when': '$item' can only be used in the input of a step with 'forEach'.", error.Errors);
        Assert.Contains(error.Errors, e => e.StartsWith("In step 'uses': System.String is needed, but step 'numbers' returns System.Collections.Generic.IReadOnlyList`1[System.Int32]", StringComparison.Ordinal));
        Assert.Contains("Step 'parallel': 'parallel' must be at least 1, but is 0.", error.Errors);

        var json = Assert.Throws<PipelineDefinitionException>(() => Fixture.Engine.CreatePipeline(PipelineJson.Parse("""
            { "name": "p", "steps": [{ "id": "a", "task": "toy.word-count", "input": { "value": "x" }, "parallel": 2 }] }
            """)));
        Assert.Contains("Step 'a': 'parallel' only applies to a step with 'forEach'.", json.Errors);
    }

    /// <summary>The log lines about one step's items.</summary>
    private List<string> ItemLines(string stepId) =>
        [.. Fixture.Log.Entries.Select(e => e.Message).Where(m => m.Contains($"(step {stepId}[", StringComparison.Ordinal))];
}
