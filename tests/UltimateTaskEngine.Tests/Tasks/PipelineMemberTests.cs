using System.Text.Json;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

/// <summary>Steps that take one member of another step's output or of the pipeline's input, and fields that make dictionaries.</summary>
public sealed class PipelineMemberTests : TaskRunner
{
    public sealed record Order(string Customer, Address? Ship, IReadOnlyDictionary<string, object?> Extra);

    public sealed record Address(string City);

    [Fact]
    public async Task Members_of_steps_and_the_input_fill_a_dictionary()
    {
        var pipeline = Fixture.Engine.CreatePipeline(PipelineJson.Parse("""
            {
              "name": "members",
              "steps": [
                { "id": "table", "task": "table.from-csv", "input": { "fields": { "text": { "value": "a\n1\n2\n3\n" } } } },
                { "id": "text", "task": "text.template", "input": { "fields": {
                    "template": { "value": "{{customer}} in {{city}} has {{rows}} rows, {{note}}, {{none}}." },
                    "values": { "fields": {
                      "customer": { "from": "$input.customer" },
                      "city": { "from": "$INPUT.ship.CITY" },
                      "note": { "from": "$input.extra.Note" },
                      "rows": { "from": "table.Rows.Count" },
                      "none": { "value": null } } } } } }
              ],
              "output": "text"
            }
            """));
        var order = new Order("Ann", new Address("Oslo"), new Dictionary<string, object?> { ["note"] = "paid" });

        var result = await Fixture.Engine.Submit(pipeline, order).Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal("Ann in Oslo has 3 rows, paid, .", result.GetOutput<string>());
    }

    [Fact]
    public async Task A_member_of_null_is_null_and_json_objects_have_members()
    {
        var pipeline = Fixture.Engine.CreatePipeline(new PipelineBuilder("nulls")
            .Step("text", "text.template", StepInput.Fields(
                ("template", StepInput.Value("[{{city}}]")),
                ("values", StepInput.Fields(("city", StepInput.From("$input.ship.city"))))))
            .Returns("text")
            .Build());

        var none = await Fixture.Engine.Submit(pipeline, new Order("Bo", null, new Dictionary<string, object?>())).Completion.WaitAsync(EngineFixture.Limit);
        var json = await Fixture.Engine.Submit(pipeline, JsonSerializer.SerializeToElement(new { Ship = new { City = "Rome" } })).Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal("[]", none.GetOutput<string>());
        Assert.Equal("[Rome]", json.GetOutput<string>());
    }

    [Fact]
    public void Members_of_steps_are_checked_when_the_pipeline_is_created()
    {
        var error = Assert.Throws<PipelineDefinitionException>(() => Fixture.Engine.CreatePipeline(new PipelineBuilder("bad")
            .Step("table", "table.from-csv", StepInput.Fields(("text", StepInput.Value("a\n1\n"))))
            .Step("limit", "table.limit", StepInput.Fields(("table", StepInput.From("table.Nope")), ("count", StepInput.Value(1L))))
            .Step("text", "text.template", StepInput.Fields(("template", StepInput.From("table.Columns"))))
            .Step("other", "text.template", StepInput.Fields(("template", StepInput.From("missing.Rows"))))
            .Build()));

        Assert.Contains(error.Errors, e => e.Contains("has no member 'Nope'") && e.Contains("'table.Nope'"));
        Assert.Contains(error.Errors, e => e.Contains("System.String is needed, but 'table.Columns' is"));
        Assert.Contains(error.Errors, e => e.Contains("there is no step 'missing'"));
    }

    [Fact]
    public async Task Members_of_the_input_are_checked_when_it_is_given()
    {
        var pipeline = Fixture.Engine.CreatePipeline(new PipelineBuilder("input")
            .Step("text", "text.template", StepInput.Fields(("template", StepInput.From("$input.customer"))))
            .Returns("text")
            .Build());

        Assert.Contains("'$input.customer' doesn't exist", Assert.Throws<ArgumentException>(() => Fixture.Engine.Submit(pipeline, new Address("Oslo"))).Message);
        Assert.Contains("takes System.String, not System.Int32", Assert.Throws<ArgumentException>(
            () => Fixture.Engine.Submit(pipeline, new Dictionary<string, object?> { ["customer"] = 5 })).Message);
        Assert.Equal("Cy", (await Fixture.Engine.Submit(pipeline, new Dictionary<string, object?> { ["CUSTOMER"] = "Cy" }).Completion.WaitAsync(EngineFixture.Limit)).GetOutput<string>());
    }

    [Fact]
    public async Task Items_of_a_list_can_come_from_anywhere()
    {
        var pipeline = Fixture.Engine.CreatePipeline(PipelineJson.Parse("""
            {
              "name": "lists",
              "steps": [
                { "id": "csv", "task": "table.from-csv", "input": { "fields": { "text": { "from": "$input.csv" } } } },
                { "id": "limit", "task": "toy.word-count", "input": { "value": "one two" } },
                { "id": "rows", "task": "table.filter", "forEach": { "from": "$input.regions" }, "input": { "fields": {
                    "table": { "from": "csv" },
                    "conditions": { "list": [
                      { "fields": { "column": { "value": "region" }, "operator": { "value": "equals" }, "value": { "from": "$item" } } },
                      { "fields": { "column": { "value": "amount" }, "operator": { "value": "greaterThan" }, "value": { "from": "limit" } } },
                      { "value": { "column": "note", "operator": "isNull" } }] } } } }
              ],
              "output": "rows"
            }
            """));
        var input = new Dictionary<string, object?>
        {
            ["csv"] = "region,amount,note\nN,1,\nN,3,\nS,4,\nS,5,x\nW,9,\n",
            ["regions"] = new[] { "N", "S" },
        };

        var tables = (await Fixture.Engine.Submit(pipeline, input).Completion.WaitAsync(EngineFixture.Limit)).GetOutput<IReadOnlyList<Table>>();

        Assert.Equal([["region,amount,note", "N,3,NULL"], ["region,amount,note", "S,4,NULL"]], tables.Select(Lines));
    }

    [Fact]
    public async Task A_list_fits_arrays_and_untyped_values_and_is_new_for_each_run()
    {
        var pipeline = Fixture.Engine.CreatePipeline(new PipelineBuilder("array")
            .Step("sum", "toy.sum-and-clear", StepInput.List(StepInput.Value(1), StepInput.From("$input.n")))
            .Returns("sum")
            .Build());

        for (var i = 0; i < 2; i++)
        {
            var input = new Dictionary<string, object?> { ["n"] = 5 };
            Assert.Equal(6, (await Fixture.Engine.Submit(pipeline, input).Completion.WaitAsync(EngineFixture.Limit)).GetOutput<int>());
        }

        Assert.Contains("item 2, which takes System.Int32", Assert.Throws<ArgumentException>(
            () => Fixture.Engine.Submit(pipeline, new Dictionary<string, object?> { ["n"] = "5" })).Message);
    }

    [Fact]
    public void Lists_are_checked_when_the_pipeline_is_created()
    {
        var error = Assert.Throws<PipelineDefinitionException>(() => Fixture.Engine.CreatePipeline(new PipelineBuilder("bad")
            .Step("words", "toy.word-count", StepInput.List(StepInput.Value("x")))
            .Step("sum", "toy.sum-and-clear", StepInput.List(StepInput.Value(1), StepInput.Value("two"), StepInput.From("nowhere")))
            .Step("each", "toy.word-count", StepInput.Item).ForEach(StepInput.List(StepInput.Value("x")))
            .Build()));

        Assert.Contains(error.Errors, e => e.Contains("'words': System.String is needed, which can't be given as a list"));
        Assert.Contains(error.Errors, e => e.Contains("'sum', item 2: System.Int32 is needed"));
        Assert.Contains(error.Errors, e => e.Contains("'sum', item 3") && e.Contains("no step 'nowhere'"));
        Assert.Contains(error.Errors, e => e.Contains("'each', 'forEach': the list must come from"));
    }

    [Fact]
    public async Task Json_input_is_read_as_the_type_each_step_needs()
    {
        var pipeline = Fixture.Engine.CreatePipeline(new PipelineBuilder("json")
            .Step("words", "toy.word-count", StepInput.From("$input.text"))
            .Step("sum", "toy.sum-and-clear", StepInput.List(StepInput.From("words"), StepInput.From("$input.n")))
            .Returns("sum")
            .Build());
        var whole = Fixture.Engine.CreatePipeline(new PipelineBuilder("whole").Step("sum", "toy.calculate", StepInput.Pipeline).Returns("sum").Build());

        var result = await Fixture.Engine.Submit(pipeline, JsonSerializer.SerializeToElement(new { text = "a b", n = 5 })).Completion.WaitAsync(EngineFixture.Limit);
        var record = await Fixture.Engine.Submit(whole, JsonSerializer.SerializeToElement(new { left = 2, right = 3 })).Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(7, result.GetOutput<int>());
        Assert.Equal(5, record.GetOutput<int>());
        foreach (var bad in new object[] { new { text = "a b", n = "5" }, new { text = 1, n = 5 }, new { text = "a b", n = (int?)null } })
        {
            Assert.Throws<ArgumentException>(() => Fixture.Engine.Submit(pipeline, JsonSerializer.SerializeToElement(bad)));
        }

        Assert.Contains("can't be read as", Assert.Throws<ArgumentException>(
            () => Fixture.Engine.Submit(whole, JsonSerializer.SerializeToElement(new { left = 2, rihgt = 3 }))).Message);
    }

    [Fact]
    public void Dictionary_fields_are_checked_too()
    {
        var error = Assert.Throws<PipelineDefinitionException>(() => Fixture.Engine.CreatePipeline(new PipelineBuilder("bad")
            .Step("text", "text.template", StepInput.Fields(
                ("template", StepInput.Value("x")),
                ("values", StepInput.Fields(("a", StepInput.Value(1)), ("A", StepInput.Value(2)), ("b", StepInput.From("nowhere"))))))
            .Build()));

        Assert.Contains(error.Errors, e => e.Contains("field 'A' is given more than once"));
        Assert.Contains(error.Errors, e => e.Contains("there is no step 'nowhere'"));
    }
}
