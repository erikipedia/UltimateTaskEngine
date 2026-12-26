using static UltimateTaskEngine.TaskRunState;

namespace UltimateTaskEngine.Tests;

public class PipelineConditionTests
{
    private const string IfElseJson = """
        {
          "name": "if-else",
          "steps": [
            { "id": "is-long", "task": "toy.is-long", "input": { "from": "$input" } },
            { "id": "long", "task": "toy.describe-run", "when": { "from": "is-long" } },
            { "id": "short", "task": "toy.describe-run", "unless": { "from": "is-long" } }
          ]
        }
        """;

    [Theory]
    [InlineData("tiny", false, false)]
    [InlineData("tiny", false, true)]
    [InlineData("more than ten characters", true, false)]
    [InlineData("more than ten characters", true, true)]
    public async Task When_and_unless_make_an_if_else(string input, bool isLong, bool fromJson)
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();
        var definition = fromJson
            ? PipelineJson.Parse(IfElseJson)
            : new PipelineBuilder("if-else")
                .Step("is-long", "toy.is-long", StepInput.Pipeline)
                .Step("long", "toy.describe-run").When(StepInput.From("is-long"))
                .Step("short", "toy.describe-run").Unless(StepInput.From("is-long"))
                .Build();

        var handle = fixture.Engine.Submit(fixture.Engine.CreatePipeline(definition), input);
        var result = await handle.Completion.WaitAsync(EngineFixture.Limit);

        Assert.True(result.Succeeded);
        Assert.Equal(isLong ? Succeeded : Skipped, handle.Steps["long"].State);
        Assert.Equal(isLong ? Skipped : Succeeded, handle.Steps["short"].State);
        var skip = Assert.Single(handle.Steps[isLong ? "short" : "long"].History);
        Assert.Equal((Created, Skipped), (skip.From, skip.To));
        Assert.Equal(isLong ? "Its 'unless' condition was true." : "Its 'when' condition was false.", skip.Reason);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public async Task Both_conditions_must_allow_the_step(bool when, bool unless, bool runs)
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();

        var handle = fixture.Submit(
            new PipelineBuilder("both").Step("a", "toy.describe-run").When(StepInput.Pipeline).Unless(StepInput.Value(unless)), when);
        await handle.Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(runs ? Succeeded : Skipped, handle.Steps["a"].State);
    }

    [Fact]
    public async Task Every_kind_of_dependent_is_skipped_too_and_the_rest_carries_on()
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();

        var handle = fixture.Submit(new PipelineBuilder("cascade")
            .Step("skipped", "toy.is-long", StepInput.Value("x")).When(StepInput.Value(false))
            .Step("uses-condition", "toy.describe-run").Unless(StepInput.From("skipped"))
            .Step("comes-after", "toy.word-count", StepInput.Value("a b"), "skipped")
            .Step("uses-output", "toy.calculate", StepInput.Fields(
                ("left", StepInput.From("comes-after")), ("right", StepInput.From("independent"))))
            .Step("independent", "toy.word-count", StepInput.Value("a b c"))
            .Returns("independent"));
        var result = await handle.Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(3, result.GetOutput<int>());
        Assert.Equal(
            ["comes-after", "skipped", "uses-condition", "uses-output"],
            handle.Steps.Where(s => s.Value.State == Skipped).Select(s => s.Key).Order());
        Assert.Contains("'comes-after'", Assert.Single(handle.Steps["uses-output"].History).Reason);
    }

    [Fact]
    public async Task Missing_output_is_explained_instead_of_returned_as_null()
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();

        var skipped = await fixture.Submit(new PipelineBuilder("skipped-output")
            .Step("a", "toy.describe-run").When(StepInput.Value(false))
            .Returns("a")).Completion.WaitAsync(EngineFixture.Limit);
        var none = await fixture.Submit(new PipelineBuilder("no-output").Step("a", "toy.describe-run"))
            .Completion.WaitAsync(EngineFixture.Limit);

        Assert.True(skipped.Succeeded);
        Assert.Contains("'a' was skipped", Assert.Throws<InvalidOperationException>(() => skipped.GetOutput<string>()).Message);
        Assert.Contains("no output step", Assert.Throws<InvalidOperationException>(() => none.GetOutput<string>()).Message);
    }

    [Fact]
    public async Task Failure_still_fails_the_pipeline_when_other_steps_were_skipped()
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();

        var handle = fixture.Submit(new PipelineBuilder("mixed")
            .Step("skipped", "toy.describe-run").When(StepInput.Value(false))
            .Step("bad", "toy.throw", StepInput.Value("Bad data.")));

        Assert.Equal(Failed, (await handle.Completion.WaitAsync(EngineFixture.Limit)).State);
        Assert.Equal(Skipped, handle.Steps["skipped"].State);
    }

    [Fact]
    public async Task An_empty_condition_fails_the_pipeline()
    {
        await using var fixture = new EngineFixture(engine => engine.AddTask<NullFlagTask>());
        fixture.Engine.Start();

        var handle = fixture.Submit(new PipelineBuilder("empty")
            .Step("flag", "test.null-flag")
            .Step("next", "toy.describe-run").When(StepInput.From("flag.allowed"))
            .Step("after", "toy.describe-run", null, "next"));
        var result = await handle.Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(Failed, result.State);
        Assert.Equal("next", Assert.IsType<PipelineStepException>(result.Error).StepId);
        Assert.Contains("'flag.allowed' is null", handle.Steps["next"].Error!.Message);
        Assert.Equal(Cancelled, handle.Steps["after"].State);
    }

    [Fact]
    public async Task Very_long_chain_can_be_skipped()
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();
        var builder = new PipelineBuilder("chain").Step("s0", "toy.describe-run").When(StepInput.Value(false));
        for (var i = 1; i < 20_000; i++)
        {
            builder.Step($"s{i}", "toy.describe-run", null, $"s{i - 1}");
        }

        var handle = fixture.Submit(builder);

        Assert.True((await handle.Completion.WaitAsync(EngineFixture.Limit)).Succeeded);
        Assert.All(handle.Steps.Values, step => Assert.Equal(Skipped, step.State));
    }

    [Fact]
    public void Builder_rejects_misplaced_conditions()
    {
        Assert.Throws<InvalidOperationException>(() => new PipelineBuilder("x").When(StepInput.Pipeline));
        Assert.Throws<InvalidOperationException>(
            () => new PipelineBuilder("x").Step("a", "toy.gate").When(StepInput.Pipeline).When(StepInput.Pipeline));
        Assert.Throws<InvalidOperationException>(
            () => new PipelineBuilder("x").Step("a", "toy.gate").Unless(StepInput.Pipeline).Unless(StepInput.Pipeline));
    }
}

public sealed record NullFlag(bool? Allowed);

[TaskType("test.null-flag")]
public sealed class NullFlagTask : ITask<None, NullFlag>
{
    public Task<NullFlag> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken) =>
        Task.FromResult(new NullFlag(null));
}
