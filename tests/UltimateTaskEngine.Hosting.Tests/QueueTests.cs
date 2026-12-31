using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace UltimateTaskEngine.Hosting.Tests;

/// <summary>A value that a job can be given, and that isn't a simple one.</summary>
public sealed record Order(int Id, DateOnly Day, IReadOnlyList<string> Lines);

[TaskType("job.order")]
public sealed class OrderTask : ITask<Order, string>
{
    public Task<string> ExecuteAsync(Order input, TaskContext context, CancellationToken cancellationToken) =>
        Task.FromResult($"{input.Id} {input.Day:yyyy-MM-dd} {string.Join('+', input.Lines)}");
}

/// <summary>
/// Queued runs and restarts. A crash is played by starting a second application on a copy of the history, taken while
/// the first one is busy: that's what a crash at that moment would leave behind.
/// </summary>
public sealed class QueueTests : HostingTestBase
{
    [Fact]
    public async Task Waiting_runs_go_after_a_normal_restart()
    {
        Log.Hold = new TaskCompletionSource();
        Guid running, second, third;
        await using (var host = await StartAsync(Line))
        {
            running = await Queue(host, 1);
            await Eventually(() => Task.FromResult(Log.Runs.Count == 1));
            (second, third) = (await Queue(host, 2), await Queue(host, 3));

            var stopping = host.Host.StopAsync(default);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Queue(host, 4));
            Log.Hold.SetResult();
            await stopping.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Single(Log.Runs);
            Assert.Equal("Succeeded", await StateAsync(host, running));
            Assert.Equal([second, third], (await History(host).GetQueuedAsync(default)).Select(r => r.Id));
        }

        await using var again = await StartAsync(Line);
        await Eventually(() => Task.FromResult(Log.Runs.Count == 3));
        await EmptyAsync(again);

        // The same ids, order and data, and the one that had ended isn't among them.
        Assert.Equal([1, 2, 3], Log.Runs.Select(r => r.Data["n"]));
        Assert.All(Log.Runs, r => Assert.Equal("queue", r.Trigger));
        Assert.Equal(("Succeeded", "Succeeded"), (await StateAsync(again, second), await StateAsync(again, third)));
    }

    [Fact]
    public async Task After_a_crash_waiting_runs_go_and_the_one_that_was_going_is_interrupted()
    {
        Log.Hold = new TaskCompletionSource();
        await using var host = await StartAsync(Line);
        var running = await Queue(host, 1);
        await Eventually(() => Task.FromResult(Log.Runs.Count == 1));
        var waiting = await Queue(host, 2);
        await UseCopyAsync(host);

        Log.Hold = null;
        await using var second = await StartAsync(Line);
        await Eventually(() => Task.FromResult(Log.Runs.Count == 2));
        await EmptyAsync(second);

        Assert.Equal([1, 2], Log.Runs.Select(r => r.Data["n"]));
        Assert.Equal("Interrupted", await StateAsync(second, running));
        Assert.Equal("Succeeded", await StateAsync(second, waiting));
    }

    [Fact]
    public async Task A_run_that_was_cut_off_is_repeated_first_if_the_job_says_so_but_not_forever()
    {
        Log.Hold = new TaskCompletionSource();
        var hosts = new List<RunningHost>();
        try
        {
            hosts.Add(await StartAsync(Repeating));
            var ids = new List<Guid> { await Queue(hosts[0], 1) };
            await Eventually(() => Task.FromResult(Log.Runs.Count == 1));
            var behind = await Queue(hosts[0], 2);

            // It "crashes" during the first and second start. The third time it's given up on.
            for (var crash = 1; crash <= 2; crash++)
            {
                var starts = crash + 1;
                await UseCopyAsync(hosts[^1]);
                hosts.Add(await StartAsync(Repeating, settle: false));
                if (crash == 1)
                {
                    await Eventually(() => Task.FromResult(Log.Runs.Count == starts));
                    Assert.Equal([1, 1], Log.Runs.Select(r => r.Data["n"]));
                    ids.Add((await History(hosts[^1]).GetQueuedAsync(default))[0].Id);
                    var old = (await History(hosts[^1]).GetRunAsync(ids[0], default))!.Value.Run;
                    Assert.Equal(("Interrupted", $"The engine stopped before the run ended. It runs again as {ids[1]}."), (old.State, old.Error));
                }
            }

            await Eventually(() => Task.FromResult(Log.Runs.Count == 3));
            Assert.Equal(2, Log.Runs.Last().Data["n"]);
            Assert.Equal("Interrupted", await StateAsync(hosts[^1], ids[1]));
            Assert.Equal(behind, Assert.Single(await History(hosts[^1]).GetQueuedAsync(default)).Id);
        }
        finally
        {
            Log.Hold.TrySetResult();
            foreach (var host in hosts)
            {
                await host.DisposeAsync();
            }
        }

        static void Repeating(TaskEngineHostBuilder h) => h.AddJob("line", Recording).RepeatInterrupted(maxStarts: 2);
    }

    [Fact]
    public async Task Being_cut_off_by_normal_stops_never_uses_up_the_starts()
    {
        Log.Hold = new TaskCompletionSource();
        for (var start = 1; start <= 4; start++)
        {
            var provider = Services(Repeating).BuildServiceProvider();
            var host = new RunningHost(provider, provider.GetRequiredService<TaskEngineHost>());
            await host.Host.StartAsync(default);
            if (start == 1)
            {
                await Queue(host, 1);
            }

            await Eventually(() => Task.FromResult(Log.Runs.Count == start));

            // No time to finish, so it's cancelled.
            await host.Host.StopAsync(new CancellationToken(canceled: true));
            var kept = Assert.Single(await History(host).GetQueuedAsync(default));
            Assert.Equal((false, 0), (kept.IsStarted, kept.Starts));
            var last = Assert.Single(await History(host).GetRunsAsync("line", 1, default));
            Assert.Equal("Cancelled", last.State);
            Assert.EndsWith($"It runs again as {kept.Id}.", last.Error);
            await provider.DisposeAsync();
        }

        // It was cut off, which isn't a failure to tell about, because it goes again.
        Assert.All(Log.Runs, r => Assert.Equal("line", r.Job));

        static void Repeating(TaskEngineHostBuilder h)
        {
            h.AddJob("line", Recording).RepeatInterrupted(maxStarts: 2).OnFailure("tell");
            h.AddJob("tell", Recording);
        }
    }

    [Fact]
    public async Task A_repeat_that_only_waited_isnt_taken_for_one_that_was_cut_off()
    {
        await using (var history = NewHistory())
        {
            await history.OpenAsync(default);
            await history.AddQueuedAsync(new QueuedRun(Guid.NewGuid(), "line", "queue", Start.UtcDateTime, Details(7), IsStarted: false, Starts: 1));
        }

        await using var host = await StartAsync(Line);
        await Eventually(() => Task.FromResult(Log.Runs.Count == 1));
        Assert.Equal(7, Log.Runs.Single().Data["n"]);
    }

    [Fact]
    public async Task A_run_that_ended_just_before_a_crash_isnt_repeated()
    {
        var id = Guid.NewGuid();
        await using (var history = NewHistory())
        {
            await history.OpenAsync(default);
            history.RecordNotStarted(new RunRecord(id, null, null, "record", "line", "queue", "Succeeded", Start.UtcDateTime, null, Start.UtcDateTime, 1, null));
            await history.AddQueuedAsync(new QueuedRun(id, "line", "queue", Start.UtcDateTime, Details(1), IsStarted: true, Starts: 1));
        }

        await using var host = await StartAsync(h => h.AddJob("line", Recording).RepeatInterrupted());
        await EmptyAsync(host);
        await Task.Delay(200);
        Assert.Empty(Log.Runs);
        Assert.Equal("Succeeded", await StateAsync(host, id));
    }

    [Fact]
    public async Task A_run_cut_off_before_its_first_step_is_still_in_the_history()
    {
        var id = Guid.NewGuid();
        await using (var history = NewHistory())
        {
            await history.OpenAsync(default);
            await history.AddQueuedAsync(new QueuedRun(id, "line", "queue", Start.UtcDateTime, Details(1), IsStarted: true, Starts: 1));
        }

        await using var host = await StartAsync(Line);
        await EmptyAsync(host);
        var run = (await History(host).GetRunAsync(id, default))!.Value.Run;
        Assert.Equal(("Interrupted", "line", "queue"), (run.State, run.Job, run.Trigger));
        Assert.Empty(Log.Runs);
    }

    [Fact]
    public async Task Runs_wait_for_a_job_that_is_gone_but_not_forever()
    {
        Log.Hold = new TaskCompletionSource();
        Guid waiting;
        await using (var host = await StartAsync(Line))
        {
            await Queue(host, 1);
            await Eventually(() => Task.FromResult(Log.Runs.Count == 1));
            waiting = await Queue(host, 2);
            var stopping = host.Host.StopAsync(default);
            Log.Hold.SetResult();
            await stopping;
        }

        await using (var without = await StartAsync(h => h.AddJob("other", Recording)))
        {
            Assert.Equal(waiting, Assert.Single(await History(without).GetQueuedAsync(default)).Id);
            Assert.Equal("Waiting", without.Host.FindWithoutJob(waiting)!.State);
        }

        Time.Advance(TimeSpan.FromDays(31));
        await using var late = await StartAsync(h => h.AddJob("other", Recording));
        Assert.Empty(await History(late).GetQueuedAsync(default));
        var run = (await History(late).GetRunAsync(waiting, default))!.Value.Run;
        Assert.Equal("Failed", run.State);
        Assert.Contains("no job 'line'", run.Error);
        Assert.Single(Log.Runs);
    }

    [Fact]
    public async Task A_waiting_run_that_no_longer_fits_fails_and_the_next_one_goes()
    {
        var id = Guid.NewGuid();
        await using (var history = NewHistory())
        {
            await history.OpenAsync(default);
            await history.AddQueuedAsync(new QueuedRun(id, "count", "queue", Start.UtcDateTime, JobData.Write(new Dictionary<string, object?> { ["old"] = 1 }, null)));
            await history.AddQueuedAsync(new QueuedRun(Guid.NewGuid(), "count", "queue", Start.UtcDateTime, "nonsense"));
            await history.AddQueuedAsync(new QueuedRun(Guid.NewGuid(), "count", "queue", Start.UtcDateTime, JobData.Write(new Dictionary<string, object?> { ["count"] = 4 }, null)));
        }

        await using var host = await StartAsync(h =>
        {
            h.AddJob("count", Data("count", "job.double")).OnFailure("tell");
            h.AddJob("tell", Recording);
        });
        await EmptyAsync(host);
        await History(host).FlushAsync(default);

        Assert.Equal(["Failed", "Failed", "Succeeded"], (await History(host).GetRunsAsync("count", 10, default)).Select(r => r.State).Order());
        Assert.Contains("'old' isn't used", (await History(host).GetRunAsync(id, default))!.Value.Run.Error);
        Assert.Equal(2, Log.Runs.Count(r => r is { Job: "tell", Failure.Job: "count" }));
    }

    [Fact]
    public async Task After_a_fatal_error_the_line_is_kept_and_the_failure_is_told_after_the_restart()
    {
        var stop = new PipelineBuilder("stop").Step("stop", "job.stop-engine").Returns("stop").Build();
        Guid behind;
        await using (var host = await StartAsync(h => Jobs(h, stop), e => e.ConfigureTask("job.stop-engine", p => p.OnFailure = FailureAction.StopEngine)))
        {
            // Another program holds the history, so all three are in line before the first can start.
            await using (var other = new SqliteConnection($"Data Source={Database}"))
            {
                await other.OpenAsync();
                await using var hold = await other.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                var queued = Enumerable.Range(0, 3).Select(_ => host.Host.QueueRunAsync("stopper")).ToList();
                await Task.Delay(200);
                await hold.RollbackAsync();
                behind = (await Task.WhenAll(queued))[1];
            }

            await Eventually(() => Task.FromResult(host.Host.Engine.Completion.IsFaulted));
        }

        await using var again = await StartAsync(h => Jobs(h, Recording));
        await Eventually(() => Task.FromResult(Log.Runs.Count == 3));
        Assert.Equal(2, Log.Runs.Count(r => r.Job == "stopper"));
        await Eventually(async () => await StateAsync(again, behind) == "Succeeded");
        var told = Log.Runs.Single(r => r.Job == "tell").Failure!;
        Assert.Equal(("stopper", "failed"), (told.Job, told.Reason));
        Assert.Contains("Stops everything.", told.Error);

        static void Jobs(TaskEngineHostBuilder h, PipelineDefinition pipeline)
        {
            h.AddJob("stopper", pipeline).OnFailure("tell");
            h.AddJob("tell", Recording);
        }
    }

    [Fact]
    public async Task Values_keep_their_type_and_value_in_the_line()
    {
        var given = new Dictionary<string, object?>
        {
            ["text"] = "007 æ \"x\"", ["yes"] = true, ["int"] = 5, ["long"] = 5L, ["decimal"] = 1.50m, ["double"] = 0.1,
            ["utc"] = new DateTime(2026, 1, 31, 12, 0, 0, 5, DateTimeKind.Utc), ["plain"] = new DateTime(2026, 1, 31), ["offset"] = Start,
            ["day"] = new DateOnly(2026, 1, 31), ["time"] = new TimeOnly(13, 5), ["span"] = TimeSpan.FromMinutes(90), ["id"] = Guid.NewGuid(),
            ["nothing"] = null,
        };
        await using var host = await StartAsync(h =>
        {
            h.AddJob("line", Recording).WithData("own", "kept apart");
            h.AddJob("order", Data("order", "job.order"));
        });

        await host.Host.QueueRunAsync("line", given);
        await Eventually(() => Task.FromResult(Log.Runs.Count == 1));
        var got = Log.Runs.Single().Data;
        Assert.Equal("kept apart", got["own"]);
        Assert.Equal(given.Count + 1, got.Count);
        Assert.All(given, g => Assert.Equal((g.Value, g.Value?.GetType()), (got[g.Key], got[g.Key]?.GetType())));
        Assert.Equal("1.50", ((decimal)got["decimal"]!).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(DateTimeKind.Utc, ((DateTime)got["utc"]!).Kind);

        // A type of one's own is read as what the step takes.
        var order = new Order(3, new DateOnly(2026, 2, 1), ["a", "b"]);
        var id = await host.Host.QueueRunAsync("order", new Dictionary<string, object?> { ["order"] = order });
        await Eventually(async () => await StateAsync(host, id) == "Succeeded");

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            host.Host.QueueRunAsync("line", new Dictionary<string, object?> { ["code"] = (Func<int>)(() => 1) }));
        Assert.Contains("Data 'code' can't be kept while the run waits", error.Message);
        Assert.Equal(0, host.Host.Runners[0].WaitingCount);
    }

    [Fact]
    public async Task Many_runs_queued_at_once_all_go_in_the_order_of_the_history()
    {
        await using var host = await StartAsync(h => h.AddJob("line", Recording).WithQueueLimit(200));
        await Task.WhenAll(Enumerable.Range(0, 100).Select(n => Task.Run(() => Queue(host, n))));
        await Eventually(() => Task.FromResult(Log.Runs.Count == 100));
        await EmptyAsync(host);
        Assert.Equal(Enumerable.Range(0, 100), Log.Runs.Select(r => (int)r.Data["n"]!).Order());
    }

    [Fact]
    public async Task A_run_that_cant_be_stored_isnt_accepted()
    {
        await using var host = await StartAsync(Line);
        await using (var other = new SqliteConnection($"Data Source={Database}"))
        {
            await other.OpenAsync();
            await using var command = other.CreateCommand();
            command.CommandText = "ALTER TABLE queue RENAME TO away";
            await command.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<SqliteException>(() => Queue(host, 1));
        await Eventually(() => Task.FromResult(host.Host.Runners[0].WaitingCount == 0));
        Assert.Empty(Log.Runs);
    }

    [Fact]
    public async Task A_missed_run_waits_for_the_line_instead_of_being_skipped()
    {
        await using (await StartAsync(Nightly))
        {
            await AdvanceUntil(() => Log.Runs.Count == 1, TimeSpan.FromHours(2));
        }

        await using (var history = NewHistory())
        {
            await history.OpenAsync(default);
            await history.AddQueuedAsync(new QueuedRun(Guid.NewGuid(), "line", "queue", Start.UtcDateTime, Details(5)));
        }

        Time.Advance(TimeSpan.FromDays(2));
        await using var second = await StartAsync(Nightly);
        await Eventually(() => Task.FromResult(Log.Runs.Count == 3));
        Assert.Equal(["queue", "schedule"], Log.Runs.Skip(1).Select(r => r.Trigger).Order());

        static void Nightly(TaskEngineHostBuilder h) => h.AddJob("line", Recording).OnSchedule("0 2 * * *", TimeZoneInfo.Utc, runMissed: true);
    }

    [Fact]
    public async Task Repeating_can_be_set_in_configuration()
    {
        await File.WriteAllTextAsync(Path.Combine(TestFolder, "text.json"), """{ "name": "text", "steps": [{ "id": "it", "task": "job.record", "input": { "from": "$input" } }] }""");
        await using var host = await StartAsync(h => h.AddJobs(Config(
            ("0:name", "a"), ("0:pipeline", "text.json"), ("0:repeatInterrupted", "true"), ("1:name", "b"), ("1:pipeline", "text.json")), TestFolder));
        Assert.Equal([3, 0], host.Host.Runners.Select(r => r.Job.MaxStarts));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TaskEngineHostBuilderProbe().Job.RepeatInterrupted(1));
    }

    private static void Line(TaskEngineHostBuilder host) => host.AddJob("line", Recording);

    private static Task<Guid> Queue(RunningHost host, int n) => host.Host.QueueRunAsync("line", new Dictionary<string, object?> { ["n"] = n });

    private static string Details(int n) => JobData.Write(new Dictionary<string, object?> { ["n"] = n }, null);

    private static async Task<string?> StateAsync(RunningHost host, Guid id) => (await History(host).GetRunAsync(id, default))?.Run.State;

    /// <summary>Waits until the history has no runs in line, so everything about them is stored.</summary>
    private static Task EmptyAsync(RunningHost host) => Eventually(async () => (await History(host).GetQueuedAsync(default)).Count == 0);

    private SqliteRunHistory NewHistory() => new(Database, TimeSpan.FromDays(30), Time, NullLogger<SqliteRunHistory>.Instance);

    /// <summary>Copies the history as it is now, for the next application to start with.</summary>
    private async Task UseCopyAsync(RunningHost host)
    {
        await History(host).FlushAsync(default);
        var copy = Path.Combine(TestFolder, $"{Guid.NewGuid():N}.db");
        await using (var connection = new SqliteConnection($"Data Source={Database}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "VACUUM INTO $copy";
            command.Parameters.AddWithValue("$copy", copy);
            await command.ExecuteNonQueryAsync();
        }

        Database = copy;
    }
}
