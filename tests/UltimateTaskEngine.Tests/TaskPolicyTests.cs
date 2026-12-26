using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using static UltimateTaskEngine.TaskRunState;

namespace UltimateTaskEngine.Tests;

public class TaskPolicyTests
{
    public static TheoryData<string, Action<TaskPolicy>> BadPolicies => new()
    {
        { nameof(TaskPolicy.Timeout), p => p.Timeout = TimeSpan.Zero },
        { nameof(TaskPolicy.Timeout), p => p.Timeout = TimeSpan.MaxValue },
        { nameof(TaskPolicy.MaxConcurrent), p => p.MaxConcurrent = 0 },
        { nameof(TaskPolicy.MaxAttempts), p => p.MaxAttempts = 0 },
        { nameof(TaskPolicy.RetryDelay), p => p.RetryDelay = TimeSpan.FromSeconds(-1) },
        { nameof(TaskPolicy.RetryBackoff), p => p.RetryBackoff = 0.5 },
        { nameof(TaskPolicy.RetryBackoff), p => p.RetryBackoff = double.NaN },
        { nameof(TaskPolicy.MaxRetryDelay), p => p.MaxRetryDelay = TimeSpan.MaxValue },
        { nameof(TaskPolicy.OnFailure), p => p.OnFailure = (FailureAction)99 },
    };

    [Theory]
    [MemberData(nameof(BadPolicies), DisableDiscoveryEnumeration = true)]
    public void Bad_policy_stops_the_engine_from_being_created(string setting, Action<TaskPolicy> change)
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => new EngineFixture(engine => engine.ConfigureTask("bad.flaky", change)));

        Assert.Contains("'bad.flaky'", error.Message);
        Assert.Contains(setting, error.Message);
    }

    [Fact]
    public void Policy_for_an_unknown_task_type_is_an_error() =>
        Assert.Contains("'toy.typo'", Assert.Throws<InvalidOperationException>(
            () => new EngineFixture(engine => engine.ConfigureTask("toy.typo", _ => { }))).Message);

    [Fact]
    public async Task Type_settings_build_on_the_defaults_in_any_order()
    {
        await using var fixture = new EngineFixture(engine =>
        {
            engine.AddTask<FlakyTask>(p => p.RetryDelay = TimeSpan.Zero);
            engine.Options.DefaultPolicy.MaxAttempts = 2;
        });
        fixture.Engine.Start();

        Assert.Equal(2, (await fixture.RunAsync("bad.flaky", 2)).GetOutput<int>());
    }

    [Fact]
    public async Task Nothing_is_retried_by_default()
    {
        await using var fixture = new EngineFixture();
        fixture.Engine.Start();

        Assert.Equal(Failed, (await fixture.RunAsync("bad.flaky", 2)).State);
    }

    [Fact]
    public async Task Retry_succeeds_and_leaves_a_full_history()
    {
        await using var fixture = new EngineFixture(WithRetries(3));
        fixture.Engine.Start();

        var handle = fixture.Engine.Submit("bad.flaky", 2);
        var result = await handle.Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(2, result.GetOutput<int>());
        Assert.Equal(2, handle.Run.Attempts);
        Assert.Null(handle.Run.Error);
        Assert.Equal(
            [Queued, Assigned, Running, WaitingForRetry, Queued, Assigned, Running, Succeeded],
            handle.Run.History.Select(h => h.To));
    }

    [Fact]
    public async Task Run_fails_with_the_last_error_when_attempts_run_out()
    {
        await using var fixture = new EngineFixture(WithRetries(3));
        fixture.Engine.Start();

        var handle = fixture.Engine.Submit("bad.flaky", 99);
        var result = await handle.Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(Failed, result.State);
        Assert.Equal("Attempt 3 failed.", result.Error!.Message);
        Assert.Equal(3, handle.Run.Attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Errors_not_worth_retrying_fail_at_once(bool filterThrows)
    {
        await using var fixture = new EngineFixture(engine => engine.ConfigureTask("bad.flaky", p =>
        {
            p.MaxAttempts = 3;
            p.RetryWhen = error => filterThrows ? throw new InvalidOperationException("Filter broke.") : error is not IOException;
        }));
        fixture.Engine.Start();

        var handle = fixture.Engine.Submit("bad.flaky", 99);

        Assert.IsType<IOException>((await handle.Completion.WaitAsync(EngineFixture.Limit)).Error);
        Assert.Equal(1, handle.Run.Attempts);
    }

    [Fact]
    public async Task Delays_grow_up_to_the_maximum()
    {
        var clock = new FakeTimeProvider();
        await using var fixture = new EngineFixture(engine =>
        {
            engine.Services.AddSingleton<TimeProvider>(clock);
            engine.ConfigureTask("bad.flaky", p =>
            {
                p.MaxAttempts = 5;
                p.RetryDelay = TimeSpan.FromMinutes(1);
                p.RetryBackoff = 3;
                p.MaxRetryDelay = TimeSpan.FromMinutes(5);
            });
        });
        fixture.Engine.Start();

        var handle = fixture.Engine.Submit("bad.flaky", 99);
        await EngineFixture.UntilAsync(() => handle.Completion.IsCompleted, () => clock.Advance(TimeSpan.FromSeconds(30)));

        var history = handle.Run.History;
        var waits = history.Index().Where(h => h.Item.To == WaitingForRetry).ToArray();
        Assert.Equal(4, waits.Length);
        Assert.All(waits.Zip([1, 3, 5, 5]), pair =>
        {
            Assert.Contains($"Next one in 00:0{pair.Second}:00", pair.First.Item.Reason);
            Assert.True(history[pair.First.Index + 1].At - pair.First.Item.At >= TimeSpan.FromMinutes(pair.Second));
        });
    }

    [Fact]
    public async Task Run_waiting_for_retry_holds_no_slot_and_can_be_cancelled()
    {
        await using var fixture = new EngineFixture(engine =>
        {
            engine.Options.MaxConcurrentTasks = 1;
            engine.Services.AddSingleton<TimeProvider>(new FakeTimeProvider());
            engine.ConfigureTask("bad.flaky", p => p.MaxAttempts = 2);
        });
        fixture.Engine.Start();

        var waiting = fixture.Engine.Submit("bad.flaky", 99);
        await EngineFixture.UntilAsync(() => waiting.Run.State == WaitingForRetry);
        Assert.IsType<IOException>(waiting.Run.Error);
        Assert.True((await fixture.RunAsync("toy.word-count", "a")).Succeeded);

        waiting.Cancel();
        Assert.Equal(Cancelled, (await waiting.Completion.WaitAsync(EngineFixture.Limit)).State);
    }

    [Fact]
    public async Task Stop_waits_for_retries()
    {
        await using var fixture = new EngineFixture(engine => engine.ConfigureTask("bad.flaky", p =>
        {
            p.MaxAttempts = 3;
            p.RetryDelay = TimeSpan.FromMilliseconds(20);
        }));
        fixture.Engine.Start();
        var handle = fixture.Engine.Submit("bad.flaky", 3);

        await fixture.Engine.StopAsync().WaitAsync(EngineFixture.Limit);

        Assert.Equal(Succeeded, handle.Run.State);
        Assert.True(fixture.Engine.Completion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Pipeline_survives_a_step_that_succeeds_on_a_retry()
    {
        await using var fixture = new EngineFixture(WithRetries(2));
        fixture.Engine.Start();

        var handle = fixture.Submit(new PipelineBuilder("retry")
            .Step("flaky", "bad.flaky", StepInput.Value(2))
            .Step("after", "toy.calculate", StepInput.Fields(("left", StepInput.From("flaky")), ("right", StepInput.Value(1))))
            .Returns("after"));

        Assert.Equal(3, (await handle.Completion.WaitAsync(EngineFixture.Limit)).GetOutput<int>());
    }

    [Theory]
    [InlineData("toy.gate")]
    [InlineData("bad.cpu-eater")]
    [InlineData("bad.wraps-cancellation")]
    public async Task Slow_task_times_out_and_each_attempt_gets_the_full_limit(string taskType)
    {
        await using var fixture = new EngineFixture(engine => engine.ConfigureTask(taskType, p =>
        {
            p.Timeout = TimeSpan.FromMilliseconds(30);
            p.MaxAttempts = 2;
            p.RetryDelay = TimeSpan.Zero;
        }));
        fixture.Engine.Start();

        var handle = fixture.Engine.Submit(taskType, None.Value);
        var result = await handle.Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(TimedOut, result.State);
        Assert.IsType<TimeoutException>(result.Error);
        Assert.Equal(2, handle.Run.History.Count(h => h.To == Running));
    }

    [Fact]
    public async Task Task_that_ignores_its_time_limit_is_reported_but_keeps_its_slot()
    {
        await using var fixture = new EngineFixture(engine =>
        {
            engine.Options.MaxConcurrentTasks = 1;
            engine.Options.CancellationGracePeriod = TimeSpan.FromMilliseconds(20);
            engine.ConfigureTask("bad.blocker", p =>
            {
                p.Timeout = TimeSpan.FromMilliseconds(20);
                p.MaxAttempts = 5;
            });
        });
        fixture.Engine.Start();

        var blocker = fixture.Engine.Submit("bad.blocker", None.Value);
        var next = fixture.Engine.Submit("toy.word-count", "a");
        Assert.Equal(TimedOut, (await blocker.Completion.WaitAsync(EngineFixture.Limit)).State);

        Assert.Equal(1, blocker.Run.Attempts);
        Assert.Equal(Queued, next.Run.State);
        Assert.Contains(fixture.Log.Entries, e => e.Level == LogLevel.Critical && e.Message.Contains("still executing"));

        fixture.Gate.Open.SetResult();
        Assert.True((await next.Completion.WaitAsync(EngineFixture.Limit)).Succeeded);
    }

    [Fact]
    public async Task Stop_reports_tasks_that_outlived_their_time_limit()
    {
        await using var fixture = new EngineFixture(engine =>
        {
            engine.Options.CancellationGracePeriod = TimeSpan.FromMilliseconds(20);
            engine.ConfigureTask("bad.blocker", p => p.Timeout = TimeSpan.FromMilliseconds(20));
        });
        fixture.Engine.Start();
        await fixture.RunAsync("bad.blocker", None.Value);

        var error = await Assert.ThrowsAsync<TimeoutException>(() => fixture.Engine.StopAsync().WaitAsync(EngineFixture.Limit));

        Assert.StartsWith("1 task(s)", error.Message);
    }

    [Fact]
    public async Task Type_at_its_limit_waits_in_order_without_holding_up_other_types()
    {
        await using var fixture = new EngineFixture(engine =>
        {
            engine.Options.MaxConcurrentTasks = 2;
            engine.ConfigureTask("toy.gate", p => p.MaxConcurrent = 1);
        });
        fixture.Engine.Start();

        var first = fixture.Engine.Submit("toy.gate", None.Value);
        await fixture.WaitForStartsAsync(1);
        var waiting = new List<TaskRunHandle>();
        for (var i = 0; i < 3; i++)
        {
            var handle = fixture.Engine.Submit("toy.gate", None.Value);
            await EngineFixture.UntilAsync(() => handle.Run.State == WaitingForResources);
            waiting.Add(handle);
        }

        Assert.True((await fixture.RunAsync("toy.word-count", "a")).Succeeded);

        waiting[0].Cancel();
        first.Cancel();
        await fixture.WaitForStartsAsync(1);
        Assert.Equal(
            [Cancelled, Running, WaitingForResources], waiting.Select(h => h.Run.State));

        fixture.Gate.Open.SetResult();
        await Task.WhenAll(waiting.Select(h => h.Completion)).WaitAsync(EngineFixture.Limit);
        Assert.Equal([Cancelled, Succeeded, Succeeded], waiting.Select(h => h.Run.State));
    }

    [Fact]
    public async Task Type_limit_holds_under_load_and_no_run_is_forgotten()
    {
        await using var fixture = new EngineFixture(engine =>
        {
            engine.Options.MaxConcurrentTasks = 8;
            engine.ConfigureTask("toy.crowd", p => p.MaxConcurrent = 3);
        });
        fixture.Engine.Start();

        var handles = new TaskRunHandle[3000];
        Parallel.For(0, handles.Length, i =>
        {
            handles[i] = fixture.Engine.Submit("toy.crowd", None.Value);
            if (i % 3 == 0)
            {
                handles[i].Cancel();
            }
        });
        await Task.WhenAll(handles.Select(h => h.Completion)).WaitAsync(EngineFixture.Limit);

        Assert.InRange(fixture.Crowd.Most, 1, 3);
        Assert.All(handles.Where((_, i) => i % 3 != 0), h => Assert.Equal(Succeeded, h.Run.State));
    }

    [Fact]
    public async Task Stop_engine_policy_stops_everything_and_tells_the_host()
    {
        await using var fixture = new EngineFixture(engine => engine.ConfigureTask("bad.flaky", p =>
        {
            p.MaxAttempts = 2;
            p.RetryDelay = TimeSpan.Zero;
            p.OnFailure = FailureAction.StopEngine;
        }));
        fixture.Engine.Start();
        var bystander = fixture.Engine.Submit("toy.gate", None.Value);
        await fixture.WaitForStartsAsync(1);

        Assert.True((await fixture.RunAsync("bad.flaky", 2)).Succeeded);
        Assert.False(fixture.Engine.Completion.IsCompleted);
        var pipeline = fixture.Submit(new PipelineBuilder("doomed").Step("bad", "bad.flaky", StepInput.Value(99)));

        var fatal = await Assert.ThrowsAsync<TaskEngineFatalException>(
            () => fixture.Engine.Completion.WaitAsync(EngineFixture.Limit));
        Assert.Equal("Attempt 2 failed.", Assert.IsType<IOException>(fatal.InnerException).Message);
        Assert.Same(pipeline.Steps["bad"], fatal.Run);
        Assert.Equal(Fatal, fatal.Run.State);
        Assert.Equal(Failed, pipeline.Run.State);
        Assert.Equal(Cancelled, bystander.Run.State);
        Assert.Throws<InvalidOperationException>(() => fixture.Engine.Submit("toy.word-count", "a"));
        await fixture.Engine.StopAsync().WaitAsync(EngineFixture.Limit);
    }

    private static Action<TaskEngineBuilder> WithRetries(int attempts) => engine => engine.ConfigureTask("bad.flaky", p =>
    {
        p.MaxAttempts = attempts;
        p.RetryDelay = TimeSpan.Zero;
    });
}
