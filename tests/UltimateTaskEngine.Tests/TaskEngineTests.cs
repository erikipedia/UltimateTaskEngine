using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine.Tests;

public class TaskEngineTests
{
    [Fact]
    public async Task Successful_run_returns_its_output_and_records_each_step()
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();

        var handle = fixture.Engine.Submit("toy.word-count", "one two three");
        var result = await handle.Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(3, result.GetOutput<int>());
        Assert.Equal(
            [TaskRunState.Queued, TaskRunState.Assigned, TaskRunState.Running, TaskRunState.Succeeded],
            handle.Run.History.Select(t => t.To));
        Assert.Equal(TaskRunState.Succeeded, handle.Run.State);
    }

    [Fact]
    public async Task Every_transition_is_logged_with_the_run_id()
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();

        var handle = fixture.Engine.Submit("toy.word-count", "one");
        await handle.Completion.WaitAsync(EngineFixture.Limit);

        var id = handle.Run.Id.ToString();
        Assert.Equal(handle.Run.History.Count, fixture.Log.Entries.Count(e => e.Message.Contains(id)));
    }

    [Fact]
    public async Task Throwing_task_fails_its_run_but_not_the_engine()
    {
        await using var fixture = new EngineFixture(engine => engine.Options.MaxConcurrentTasks = 1);
        fixture.Engine.Start();

        var failed = await fixture.RunAsync("toy.throw", "Bad data.");
        var next = await fixture.RunAsync("toy.word-count", "still alive");

        Assert.Equal(TaskRunState.Failed, failed.State);
        Assert.Equal("Bad data.", Assert.IsType<InvalidDataException>(failed.Error).Message);
        Assert.Same(failed.Error, Assert.Throws<InvalidOperationException>(() => failed.GetOutput<None>()).InnerException);
        Assert.Contains(fixture.Log.Entries, e => e.Level == LogLevel.Error && e.Exception == failed.Error);
        Assert.Equal(2, next.GetOutput<int>());
    }

    [Theory]
    [InlineData("toy.out-of-memory", TaskRunState.OutOfMemory)]
    [InlineData("toy.not-ready", TaskRunState.CannotExecute)]
    [InlineData("toy.foreign-cancel", TaskRunState.Failed)]
    public async Task Other_endings_get_their_own_state(string taskType, TaskRunState expected)
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();

        Assert.Equal(expected, (await fixture.RunAsync(taskType, None.Value)).State);
    }

    [Fact]
    public async Task Task_instance_is_disposed_and_a_failing_dispose_fails_the_run()
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();

        Assert.Equal(TaskRunState.Succeeded, (await fixture.RunAsync("toy.disposable", false)).State);
        Assert.Equal(TaskRunState.Failed, (await fixture.RunAsync("toy.disposable", true)).State);
        Assert.Equal(2, fixture.Gate.Disposals);
    }

    [Fact]
    public async Task Concurrency_limit_is_used_fully_and_never_exceeded()
    {
        await using var fixture = new EngineFixture(engine => engine.Options.MaxConcurrentTasks = 2);
        fixture.Engine.Start();

        var handles = Enumerable.Range(0, 5).Select(_ => fixture.Engine.Submit("toy.gate", None.Value)).ToArray();
        await fixture.WaitForStartsAsync(2);

        Assert.Equal(2, handles.Count(h => h.Run.State == TaskRunState.Running));
        Assert.Equal(3, handles.Count(h => h.Run.State == TaskRunState.Queued));

        fixture.Gate.Open.SetResult();
        var results = await Task.WhenAll(handles.Select(h => h.Completion)).WaitAsync(EngineFixture.Limit);
        Assert.All(results, r => Assert.True(r.Succeeded));
    }

    [Fact]
    public async Task Queued_run_can_be_cancelled_and_never_starts()
    {
        await using var fixture = new EngineFixture(engine => engine.Options.MaxConcurrentTasks = 1);
        fixture.Engine.Start();
        var blocker = fixture.Engine.Submit("toy.gate", None.Value);
        await fixture.WaitForStartsAsync(1);

        var queued = fixture.Engine.Submit("toy.gate", None.Value);
        queued.Cancel();

        Assert.Equal(TaskRunState.Cancelled, (await queued.Completion.WaitAsync(EngineFixture.Limit)).State);
        fixture.Gate.Open.SetResult();
        Assert.True((await blocker.Completion.WaitAsync(EngineFixture.Limit)).Succeeded);
        await fixture.Engine.StopAsync().WaitAsync(EngineFixture.Limit);
        Assert.Equal(0, fixture.Gate.Started.CurrentCount);
    }

    [Fact]
    public async Task Running_task_can_be_cancelled()
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();
        var handle = fixture.Engine.Submit("toy.gate", None.Value);
        await fixture.WaitForStartsAsync(1);

        handle.Cancel();

        Assert.Equal(TaskRunState.Cancelled, (await handle.Completion.WaitAsync(EngineFixture.Limit)).State);
        handle.Cancel();
    }

    [Fact]
    public async Task Bad_submissions_are_rejected_at_once()
    {
        await using var fixture = new EngineFixture();

        Assert.Throws<KeyNotFoundException>(() => fixture.Engine.Submit("toy.missing", null));
        Assert.Throws<ArgumentException>(() => fixture.Engine.Submit("toy.word-count", 42));
        Assert.Throws<ArgumentException>(() => fixture.Engine.Submit("toy.gate", null));
    }

    [Fact]
    public async Task Stop_finishes_queued_work_and_refuses_more()
    {
        await using var fixture = new EngineFixture(engine => engine.Options.MaxConcurrentTasks = 1);
        var handles = Enumerable.Range(0, 20).Select(_ => fixture.Engine.Submit("toy.word-count", "a b")).ToArray();
        fixture.Engine.Start();

        await fixture.Engine.StopAsync().WaitAsync(EngineFixture.Limit);

        Assert.All(handles, h => Assert.Equal(TaskRunState.Succeeded, h.Run.State));
        Assert.Throws<InvalidOperationException>(() => fixture.Engine.Submit("toy.word-count", "late"));
        Assert.Throws<InvalidOperationException>(fixture.Engine.Start);
    }

    [Fact]
    public async Task Stop_cancels_what_is_left_when_its_token_is_cancelled()
    {
        await using var fixture = new EngineFixture(engine => engine.Options.MaxConcurrentTasks = 1);
        fixture.Engine.Start();
        var running = fixture.Engine.Submit("toy.gate", None.Value);
        var queued = fixture.Engine.Submit("toy.gate", None.Value);
        await fixture.WaitForStartsAsync(1);

        await fixture.Engine.StopAsync(new CancellationToken(canceled: true)).WaitAsync(EngineFixture.Limit);

        Assert.Equal(TaskRunState.Cancelled, running.Run.State);
        Assert.Equal(TaskRunState.Cancelled, queued.Run.State);
    }

    [Fact]
    public async Task Stop_says_so_when_a_task_ignores_cancellation()
    {
        await using var fixture = new EngineFixture(engine => engine.Options.CancellationGracePeriod = TimeSpan.Zero);
        fixture.Engine.Start();
        fixture.Engine.Submit("toy.stubborn", None.Value);
        await fixture.WaitForStartsAsync(1);

        var stop = fixture.Engine.StopAsync(new CancellationToken(canceled: true));

        await Assert.ThrowsAsync<TimeoutException>(() => stop.WaitAsync(EngineFixture.Limit));
        Assert.Contains(fixture.Log.Entries, e => e.Level == LogLevel.Critical);
    }

    [Fact]
    public async Task Stopping_an_engine_that_never_started_cancels_its_runs()
    {
        await using var fixture = new EngineFixture();
        var handle = fixture.Engine.Submit("toy.word-count", "a");

        await fixture.Engine.StopAsync().WaitAsync(EngineFixture.Limit);

        Assert.Equal(TaskRunState.Cancelled, (await handle.Completion.WaitAsync(EngineFixture.Limit)).State);
    }

    [Fact]
    public async Task Observers_see_every_transition_even_if_another_observer_throws()
    {
        var recorder = new RecordingObserver();
        await using var fixture = new EngineFixture(engine => engine.Services
            .AddSingleton<ITaskRunObserver, ThrowingObserver>()
            .AddSingleton<ITaskRunObserver>(recorder));
        fixture.Engine.Start();

        var handle = fixture.Engine.Submit("toy.word-count", "a");
        Assert.True((await handle.Completion.WaitAsync(EngineFixture.Limit)).Succeeded);

        Assert.Equal(handle.Run.History, recorder.Seen);
    }

    [Fact]
    public async Task Racing_cancellations_always_end_every_run_exactly_once()
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();

        var handles = new TaskRunHandle[2000];
        Parallel.For(0, handles.Length, i =>
        {
            handles[i] = fixture.Engine.Submit("toy.word-count", "a b");
            if (i % 2 == 0)
            {
                handles[i].Cancel();
            }
        });
        await Task.WhenAll(handles.Select(h => h.Completion)).WaitAsync(EngineFixture.Limit);

        Assert.All(handles, h => Assert.Single(h.Run.History, t => TaskRunLifecycle.IsFinal(t.To)));
        Assert.All(handles.Where((_, i) => i % 2 == 1), h => Assert.Equal(TaskRunState.Succeeded, h.Run.State));
    }

    [Fact]
    public void Invalid_settings_stop_the_engine_from_being_created() =>
        Assert.Throws<InvalidOperationException>(
            () => new EngineFixture(engine => engine.Options.MaxConcurrentTasks = 0));

    private sealed class ThrowingObserver : ITaskRunObserver
    {
        public void OnTransition(TaskRun run, TaskRunTransition transition) =>
            throw new InvalidOperationException("Observer failed.");
    }

    private sealed class RecordingObserver : ITaskRunObserver
    {
        public List<TaskRunTransition> Seen { get; } = [];

        public void OnTransition(TaskRun run, TaskRunTransition transition) => Seen.Add(transition);
    }
}
