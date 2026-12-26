using static UltimateTaskEngine.TaskRunState;

namespace UltimateTaskEngine.Tests;

public class PipelineRunTests
{
    [Fact]
    public async Task Data_flows_through_branches_and_a_join()
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();

        // Listed out of order on purpose: what a step needs decides when it runs.
        var handle = fixture.Submit(
            new PipelineBuilder("join")
                .Step("product", "toy.calculate", StepInput.Fields(
                    ("left", StepInput.From("words")),
                    ("right", StepInput.From("sum")),
                    ("operation", StepInput.Value(Operation.Multiply))))
                .Step("sum", "toy.calculate", StepInput.Fields(("Left", StepInput.From("words")), ("Right", StepInput.Value(10))))
                .Step("words", "toy.word-count", StepInput.Pipeline)
                .Returns("product"),
            "one two three");
        var result = await handle.Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(3 * (3 + 10), result.GetOutput<int>());
        Assert.Equal([WaitingForChildren, Succeeded], handle.Run.History.Select(h => h.To));
        Assert.All(handle.Steps.Values, step =>
        {
            Assert.Equal(Succeeded, step.State);
            Assert.Equal(handle.Run.Id, step.ParentId);
        });
    }

    [Fact]
    public async Task One_pipeline_can_run_many_times_at_once_without_mixing_values()
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();
        var pipeline = fixture.Engine.CreatePipeline(new PipelineBuilder("square")
            .Step("count", "toy.word-count", StepInput.Pipeline)
            .Step("square", "toy.calculate", StepInput.Fields(
                ("left", StepInput.From("count")),
                ("right", StepInput.From("count")),
                ("operation", StepInput.Value(Operation.Multiply))))
            .Returns("square")
            .Build());

        var handles = Enumerable.Range(0, 300)
            .AsParallel().AsOrdered()
            .Select(i => fixture.Engine.Submit(pipeline, string.Join(' ', Enumerable.Repeat("x", i))))
            .ToArray();
        var results = await Task.WhenAll(handles.Select(h => h.Completion)).WaitAsync(EngineFixture.Limit);

        Assert.Equal(Enumerable.Range(0, 300).Select(i => i * i), results.Select(r => r.GetOutput<int>()));
    }

    [Fact]
    public async Task Independent_steps_run_at_the_same_time_and_the_pipeline_takes_no_slot()
    {
        await using var fixture = new EngineFixture(engine => engine.Options.MaxConcurrentTasks = 2);
        fixture.Engine.Start();

        var handle = fixture.Submit(new PipelineBuilder("branches")
            .Step("a", "toy.gate")
            .Step("b", "toy.gate")
            .Step("last", "toy.describe-run", null, "a", "b")
            .Returns("last"));
        await fixture.WaitForStartsAsync(2);

        Assert.Equal(WaitingForChildren, handle.Run.State);
        Assert.Equal(Created, handle.Steps["last"].State);
        fixture.Gate.Open.SetResult();
        var result = await handle.Completion.WaitAsync(EngineFixture.Limit);
        Assert.Equal($"last {handle.Run.Id}", result.GetOutput<string>());
    }

    [Fact]
    public async Task Failing_step_fails_the_pipeline_and_cancels_the_rest()
    {
        await using var fixture = new EngineFixture(engine => engine.Options.MaxConcurrentTasks = 2);
        fixture.Engine.Start();

        var handle = fixture.Submit(new PipelineBuilder("broken")
            .Step("running", "toy.gate")
            .Step("bad", "toy.throw", StepInput.Value("Bad data."))
            .Step("never", "toy.word-count", StepInput.Value("x"), "bad"));
        var result = await handle.Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(Failed, result.State);
        var error = Assert.IsType<PipelineStepException>(result.Error);
        Assert.Equal("bad", error.StepId);
        Assert.Equal("Bad data.", Assert.IsType<InvalidDataException>(error.InnerException).Message);
        Assert.Equal(Cancelled, handle.Steps["running"].State);
        var never = Assert.Single(handle.Steps["never"].History);
        Assert.Equal((Created, Cancelled), (never.From, never.To));
        Assert.Contains("'bad'", never.Reason);
    }

    [Fact]
    public async Task Step_that_cannot_execute_fails_the_pipeline()
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();

        var handle = fixture.Submit(new PipelineBuilder("not-ready").Step("only", "toy.not-ready"));
        var result = await handle.Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(CannotExecute, Assert.IsType<PipelineStepException>(result.Error).State);
    }

    [Fact]
    public async Task Input_that_rejects_its_values_fails_the_step_and_not_the_engine()
    {
        await using var fixture = new EngineFixture(engine => engine.Options.MaxConcurrentTasks = 1);
        fixture.Engine.Start();

        var handle = fixture.Submit(
            new PipelineBuilder("picky").Step("only", "toy.picky", StepInput.Fields(("number", StepInput.Pipeline))), -1);
        var result = await handle.Completion.WaitAsync(EngineFixture.Limit);

        Assert.IsType<ArgumentOutOfRangeException>(result.Error!.InnerException);
        Assert.True((await fixture.RunAsync("toy.word-count", "still alive")).Succeeded);
    }

    [Fact]
    public async Task Cancelling_a_pipeline_cancels_running_queued_and_unstarted_steps()
    {
        await using var fixture = new EngineFixture(engine => engine.Options.MaxConcurrentTasks = 1);
        fixture.Engine.Start();
        var handle = fixture.Submit(new PipelineBuilder("cancelled")
            .Step("running", "toy.gate")
            .Step("queued", "toy.gate")
            .Step("unstarted", "toy.gate", null, "running"));
        await fixture.WaitForStartsAsync(1);

        handle.Cancel();

        Assert.Equal(Cancelled, (await handle.Completion.WaitAsync(EngineFixture.Limit)).State);
        Assert.All(handle.Steps.Values, step => Assert.Equal(Cancelled, step.State));
        handle.Cancel();
    }

    [Fact]
    public async Task Stop_lets_a_started_pipeline_finish_its_later_steps()
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();
        var pipeline = new PipelineBuilder("stopping")
            .Step("first", "toy.gate")
            .Step("second", "toy.word-count", StepInput.Value("a b"), "first")
            .Step("third", "toy.calculate", StepInput.Fields(("left", StepInput.From("second")), ("right", StepInput.Value(1))))
            .Returns("third");
        var handle = fixture.Submit(pipeline);
        await fixture.WaitForStartsAsync(1);

        var stop = fixture.Engine.StopAsync();
        Assert.Throws<InvalidOperationException>(() => fixture.Submit(pipeline));
        fixture.Gate.Open.SetResult();
        await stop.WaitAsync(EngineFixture.Limit);

        Assert.Equal(3, (await handle.Completion.WaitAsync(EngineFixture.Limit)).GetOutput<int>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Forced_stop_reports_pipelines_as_cancelled_not_failed(bool started)
    {
        await using var fixture = new EngineFixture();
        if (started)
        {
            fixture.Engine.Start();
        }

        var handle = fixture.Submit(new PipelineBuilder("stopped")
            .Step("first", "toy.gate")
            .Step("second", "toy.gate", null, "first"));
        if (started)
        {
            await fixture.WaitForStartsAsync(1);
        }

        await fixture.Engine.StopAsync(new CancellationToken(canceled: true)).WaitAsync(EngineFixture.Limit);

        Assert.Equal(Cancelled, (await handle.Completion.WaitAsync(EngineFixture.Limit)).State);
        Assert.All(handle.Steps.Values, step => Assert.Equal(Cancelled, step.State));
    }

    [Fact]
    public async Task Wrong_pipeline_input_is_rejected_before_anything_runs()
    {
        await using var fixture = new EngineFixture();
        var used = new PipelineBuilder("used").Step("count", "toy.word-count", StepInput.Pipeline);
        var unused = new PipelineBuilder("unused").Step("gate", "toy.gate");

        Assert.Contains("step 'count'", Assert.Throws<ArgumentException>(() => fixture.Submit(used, 42)).Message);
        Assert.Throws<ArgumentException>(() => fixture.Submit(unused, "extra"));
    }

    [Fact]
    public async Task Pipeline_from_another_engine_is_rejected()
    {
        await using var first = new EngineFixture();
        await using var second = new EngineFixture();
        var pipeline = first.Engine.CreatePipeline(new PipelineBuilder("foreign").Step("gate", "toy.gate").Build());

        Assert.Throws<ArgumentException>(() => second.Engine.Submit(pipeline));
    }

    [Fact]
    public async Task Racing_cancellations_always_end_every_pipeline_and_step()
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();
        var pipeline = fixture.Engine.CreatePipeline(new PipelineBuilder("race")
            .Step("a", "toy.word-count", StepInput.Pipeline)
            .Step("b", "toy.word-count", StepInput.Pipeline)
            .Step("c", "toy.calculate", StepInput.Fields(("left", StepInput.From("a")), ("right", StepInput.From("b"))))
            .Step("d", "toy.throw", StepInput.Value("Expected."), "c")
            .Build());

        var handles = new PipelineRunHandle[1000];
        Parallel.For(0, handles.Length, i =>
        {
            handles[i] = fixture.Engine.Submit(pipeline, "x y");
            if (i % 2 == 0)
            {
                handles[i].Cancel();
            }
        });
        await Task.WhenAll(handles.Select(h => h.Completion)).WaitAsync(EngineFixture.Limit);

        Assert.All(handles, h => Assert.All(
            h.Steps.Values.Append(h.Run), run => Assert.Single(run.History, t => TaskRunLifecycle.IsFinal(t.To))));
        Assert.All(handles.Where((_, i) => i % 2 == 1), h => Assert.Equal(Failed, h.Run.State));
    }
    [Fact]
    public async Task Every_step_item_and_attempt_sees_the_same_start_time()
    {
        await using var fixture = new EngineFixture(engine => engine.ConfigureTask("toy.started-at", policy =>
        {
            policy.MaxAttempts = 2;
            policy.RetryDelay = TimeSpan.FromMilliseconds(20);
        }));
        fixture.Engine.Start();

        var handle = fixture.Submit(new PipelineBuilder("start")
            .Step("first", "toy.started-at", StepInput.Value(2))
            .Step("items", "toy.started-at", StepInput.Item, "first").ForEach(StepInput.Value(new[] { 1, 2 }))
            .Returns("items"));
        var items = (await handle.Completion.WaitAsync(EngineFixture.Limit)).GetOutput<IReadOnlyList<DateTimeOffset>>();
        var alone = fixture.Engine.Submit("toy.started-at", 2);

        Assert.Equal([handle.Run.CreatedAt, handle.Run.CreatedAt], items);
        Assert.Equal(alone.Run.CreatedAt, (await alone.Completion.WaitAsync(EngineFixture.Limit)).GetOutput<DateTimeOffset>());
    }

}
