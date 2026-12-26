namespace UltimateTaskEngine.Tests;

public class PipelineJsonTests
{
    [Fact]
    public async Task Pipeline_from_json_runs_like_one_from_code()
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();
        var definition = PipelineJson.Parse("""
            {
              "name": "from-json",
              "steps": [
                { "id": "words", "task": "toy.word-count", "input": { "from": "$input" } },
                { "id": "wait", "task": "toy.describe-run", "after": ["words"] },
                {
                  "id": "total",
                  "task": "toy.calculate",
                  "input": {
                    "fields": {
                      "left": { "from": "words" },
                      "right": { "value": 10 },
                      "operation": { "value": "Multiply" }
                    }
                  },
                  "after": ["wait"], // Comments and trailing commas are fine.
                },
              ],
              "output": "total"
            }
            """);

        var handle = fixture.Engine.Submit(fixture.Engine.CreatePipeline(definition), "one two three");

        Assert.Equal(30, (await handle.Completion.WaitAsync(EngineFixture.Limit)).GetOutput<int>());
        Assert.Equal(["total", "wait", "words"], handle.Steps.Keys.Order());
    }

    [Fact]
    public async Task Whole_objects_can_be_given_as_a_value()
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();
        var pipeline = fixture.Engine.CreatePipeline(Single("toy.calculate", """{ "left": 4, "right": 5 }"""));

        Assert.Equal(9, (await fixture.Engine.Submit(pipeline).Completion.WaitAsync(EngineFixture.Limit)).GetOutput<int>());
    }

    [Fact]
    public async Task Task_that_changes_its_input_does_not_affect_later_runs()
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();
        var pipeline = fixture.Engine.CreatePipeline(Single("toy.sum-and-clear", "[1, 2, 3]"));

        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(6, (await fixture.Engine.Submit(pipeline).Completion.WaitAsync(EngineFixture.Limit)).GetOutput<int>());
        }
    }

    [Theory]
    [InlineData("toy.calculate", """{ "left": 1 }""")]
    [InlineData("toy.calculate", """{ "left": 1, "right": 2, "extra": 3 }""")]
    [InlineData("toy.calculate", """{ "left": 1, "right": "two" }""")]
    [InlineData("toy.calculate", """{ "left": 1, "right": 2, "operation": "Divide" }""")]
    [InlineData("toy.picky", """{ "number": null }""")]
    [InlineData("toy.picky", """{ "number": -1 }""")]
    [InlineData("toy.word-count", "5")]
    public async Task Value_that_does_not_fit_the_task_is_found_before_anything_runs(string task, string value)
    {
        await using var fixture = new EngineFixture();

        var error = Assert.Throws<PipelineDefinitionException>(() => fixture.Engine.CreatePipeline(Single(task, value)));

        Assert.Contains("In step 'only': the value can't be read as", Assert.Single(error.Errors));
    }

    [Theory]
    [InlineData("not json", "invalid")]
    [InlineData("null", "null")]
    [InlineData("""{ "steps": [] }""", "name")]
    [InlineData("""{ "name": "x" }""", "steps")]
    [InlineData("""{ "name": "x", "steps": [null] }""", "A step is null")]
    [InlineData("""{ "name": "x", "steps": [], "ouput": "a" }""", "ouput")]
    [InlineData("""{ "name": "x", "name": "y", "steps": [] }""", "name")]
    [InlineData("""{ "name": "x", "steps": [{ "id": "a" }] }""", "task")]
    [InlineData("""{ "name": "x", "steps": [{ "id": "a", "task": "t", "input": {} }] }""", "In step 'a': the input needs exactly one")]
    [InlineData("""{ "name": "x", "steps": [{ "id": "a", "task": "t", "input": { "from": "b", "value": null } }] }""", "exactly one")]
    [InlineData("""{ "name": "x", "steps": [{ "id": "a", "task": "t", "input": { "fields": { "f": null } } }] }""", "field 'f'")]
    [InlineData("""{ "name": "x", "steps": [{ "id": "a", "task": "t", "input": { "list": [{ "value": 1 }, null] } }] }""", "In step 'a', item 2")]
    [InlineData("""{ "name": "x", "steps": [{ "id": "a", "task": "t", "input": { "list": [], "value": 1 } }] }""", "exactly one")]
    [InlineData("""{ "name": "x", "steps": [{ "id": "a", "task": "t", "when": {} }] }""", "condition 'when': the input needs exactly one")]
    public void Malformed_json_is_rejected_with_a_useful_message(string json, string expected)
    {
        var error = Assert.Throws<PipelineDefinitionException>(() => PipelineJson.Parse(json));

        Assert.Contains(expected, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static PipelineDefinition Single(string task, string value) => PipelineJson.Parse(
        $$"""{ "name": "single", "steps": [{ "id": "only", "task": "{{task}}", "input": { "value": {{value}} } }], "output": "only" }""");
}
