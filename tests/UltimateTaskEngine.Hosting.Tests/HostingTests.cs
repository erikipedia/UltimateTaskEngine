using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace UltimateTaskEngine.Hosting.Tests;

/// <summary>Remembers what jobs were given, and can make them wait or fail.</summary>
public sealed class JobLog
{
    public ConcurrentQueue<JobRun> Runs { get; } = new();

    public TaskCompletionSource? Hold { get; set; }

    public bool Fail { get; set; }

    /// <summary>Jobs that always fail.</summary>
    public HashSet<string> FailingJobs { get; } = [];
}

[TaskType("job.double")]
public sealed class DoubleTask : ITask<int, int>
{
    public Task<int> ExecuteAsync(int input, TaskContext context, CancellationToken cancellationToken) => Task.FromResult(input * 2);
}

[TaskType("job.text")]
public sealed class TextTask : ITask<string, string>
{
    public Task<string> ExecuteAsync(string input, TaskContext context, CancellationToken cancellationToken) => Task.FromResult(input);
}

[TaskType("agent.shout")]
public sealed class ShoutTask : ITask<string, string>
{
    public Task<string> ExecuteAsync(string input, TaskContext context, CancellationToken cancellationToken) =>
        Task.FromResult(input.ToUpperInvariant() + "!");
}

[TaskType("job.record")]
public sealed class RecordJobTask(JobLog log) : ITask<JobRun, string>
{
    public async Task<string> ExecuteAsync(JobRun input, TaskContext context, CancellationToken cancellationToken)
    {
        log.Runs.Enqueue(input);
        if (log.Hold is { } hold)
        {
            await hold.Task.WaitAsync(cancellationToken);
        }

        return log.Fail || log.FailingJobs.Contains(input.Job) ? throw new InvalidOperationException("Told to fail.") : input.Job;
    }
}

[TaskType("job.stop-engine")]
public sealed class StopEngineTask : ITask<None, None>
{
    public Task<None> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Stops everything.");
}

public sealed class HostingTests : HostingTestBase
{
    private static readonly X509Certificate2 AgentServerCertificate = AgentCertificates.CreateSelfSigned("localhost");

    [Fact]
    public async Task A_schedule_runs_the_job_and_tells_it_when_it_last_succeeded()
    {
        await using var host = await StartAsync(h => h.AddJob("every5", Recording).OnSchedule("*/5 * * * *", TimeZoneInfo.Utc));

        await AdvanceUntil(() => Log.Runs.Count == 1, TimeSpan.FromMinutes(5));
        await Settle(host);
        Log.Fail = true;
        await AdvanceUntil(() => Log.Runs.Count == 2, TimeSpan.FromMinutes(5));
        await Settle(host);
        Log.Fail = false;
        await AdvanceUntil(() => Log.Runs.Count == 3, TimeSpan.FromMinutes(5));
        await Settle(host);
        await AdvanceUntil(() => Log.Runs.Count == 4, TimeSpan.FromMinutes(5));

        var runs = Log.Runs.ToArray();
        Assert.All(runs, r => Assert.Equal(("every5", "schedule", null), (r.Job, r.Trigger, r.FilePath)));
        Assert.Equal([Start.AddMinutes(5), Start.AddMinutes(10), Start.AddMinutes(15), Start.AddMinutes(20)], runs.Select(r => new DateTimeOffset(r.StartedAt)));
        Assert.Null(runs[0].LastSuccessAt);

        // The second run failed, so the third is told about the first.
        Assert.Equal([Start.AddMinutes(5).UtcDateTime, Start.AddMinutes(5).UtcDateTime, Start.AddMinutes(15).UtcDateTime], runs.Skip(1).Select(r => r.LastSuccessAt));

        // The last run may still be going, although its task has been counted.
        await Eventually(async () => (await History(host).GetRunsAsync("every5", 10, default)).Count(r => r.State is "Succeeded" or "Failed") == 4);
        var history = await History(host).GetRunsAsync("every5", 10, default);
        Assert.Equal(["Succeeded", "Succeeded", "Failed", "Succeeded"], history.Select(r => r.State));
        Assert.All(history, r => Assert.Equal("schedule", r.Trigger));
        Assert.Contains("Told to fail", history[2].Error);
    }

    [Fact]
    public async Task A_run_that_is_due_while_the_last_is_going_is_skipped()
    {
        Log.Hold = new TaskCompletionSource();
        await using var host = await StartAsync(h => h.AddJob("slow", Recording).OnSchedule("* * * * *", TimeZoneInfo.Utc));

        await AdvanceUntil(() => Log.Runs.Count == 1, TimeSpan.FromMinutes(1));
        Time.Advance(TimeSpan.FromMinutes(3));
        await Task.Delay(200);
        Assert.Single(Log.Runs);
        // Bounded, so a host that waits instead of skipping fails the test rather than hanging it.
        Assert.Null(await host.Host.RunNowAsync("slow").WaitAsync(TimeSpan.FromSeconds(10)));

        Log.Hold.SetResult();
        Log.Hold = null;
        await Settle(host);
        await AdvanceUntil(() => Log.Runs.Count == 2, TimeSpan.FromMinutes(1));
        Assert.Equal(Start.AddMinutes(5), new DateTimeOffset(Log.Runs.Last().StartedAt));
    }

    [Fact]
    public async Task A_missed_run_is_made_up_only_if_asked()
    {
        await using (await StartAsync(h => h.AddJob("nightly", Recording).OnSchedule("0 2 * * *", TimeZoneInfo.Utc)))
        {
            await AdvanceUntil(() => Log.Runs.Count == 1, TimeSpan.FromHours(2));
        }

        Time.Advance(TimeSpan.FromDays(2));
        await using (await StartAsync(h => h.AddJob("nightly", Recording).OnSchedule("0 2 * * *", TimeZoneInfo.Utc)))
        {
            await Task.Delay(300);
            Assert.Single(Log.Runs);
        }

        await using var asked = await StartAsync(h => h.AddJob("nightly", Recording).OnSchedule("0 2 * * *", TimeZoneInfo.Utc, runMissed: true));
        await Eventually(() => Task.FromResult(Log.Runs.Count == 2));
        Assert.Equal(Start.AddHours(2).UtcDateTime, Log.Runs.Last().LastSuccessAt);
    }

    [Fact]
    public async Task Files_are_taken_once_when_quiet_and_unlocked()
    {
        var (input, done, failed) = (Folder("in"), Folder("done"), Folder("failed"));
        await using var host = await StartAsync(h => h.AddJob("files", Recording).OnFileArrival(input, "*.csv", o =>
        {
            (o.DoneFolder, o.FailedFolder, o.PollInterval, o.QuietFor) = (done, failed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3));
        }));
        var a = Path.Combine(input, "a.csv");
        await File.WriteAllTextAsync(a, "a");
        await File.WriteAllTextAsync(Path.Combine(input, "ignored.txt"), "x");

        // Seen, but not quiet for long enough yet.
        Time.Advance(TimeSpan.FromSeconds(1));
        await Task.Delay(300);
        Assert.Empty(Log.Runs);

        await AdvanceUntil(() => Log.Runs.Count == 1, TimeSpan.FromSeconds(1));
        Assert.Equal(("files", "file", a), (Log.Runs.Single().Job, Log.Runs.Single().Trigger, Log.Runs.Single().FilePath));

        // First seen at 0 s or 1 s, depending on whether it was there before the first look. Either way, it's quiet for 3 s first.
        Assert.True(Log.Runs.Single().StartedAt >= Start.AddSeconds(3).UtcDateTime, $"Taken at {Log.Runs.Single().StartedAt:HH:mm:ss}.");
        await Eventually(() => Task.FromResult(File.Exists(Path.Combine(done, "a.csv"))));

        // Locked while being written: left alone until it's free.
        var b = Path.Combine(input, "b.csv");
        await using (var writing = new FileStream(b, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            writing.Write("b"u8);
            await writing.FlushAsync();
            for (var i = 0; i < 6; i++)
            {
                Time.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(100);
            }

            Assert.Single(Log.Runs);
        }

        Log.Fail = true;
        await AdvanceUntil(() => Log.Runs.Count == 2, TimeSpan.FromSeconds(1));
        await Eventually(() => Task.FromResult(File.Exists(Path.Combine(failed, "b.csv"))));
        Assert.True(File.Exists(Path.Combine(input, "ignored.txt")));
    }

    [Fact]
    public async Task A_file_left_in_place_is_taken_again_only_when_it_changes()
    {
        var input = Folder("in");
        var path = Path.Combine(input, "a.csv");
        await File.WriteAllTextAsync(path, "one");
        await using (await StartAsync(FileJob(input)))
        {
            await AdvanceUntil(() => Log.Runs.Count == 1, TimeSpan.FromSeconds(1));
            for (var i = 0; i < 5; i++)
            {
                Time.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(50);
            }

            Assert.Single(Log.Runs);
        }

        // Remembered across a restart.
        await using var again = await StartAsync(FileJob(input));
        for (var i = 0; i < 3; i++)
        {
            Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(100);
        }

        Assert.Single(Log.Runs);
        await File.WriteAllTextAsync(path, "two, longer");
        await AdvanceUntil(() => Log.Runs.Count == 2, TimeSpan.FromSeconds(1));

        static Action<TaskEngineHostBuilder> FileJob(string folder) => h => h.AddJob("files", Recording)
            .OnFileArrival(folder, "*.csv", o => (o.PollInterval, o.QuietFor) = (TimeSpan.FromSeconds(1), TimeSpan.Zero));
    }

    [Fact]
    public async Task A_file_is_remembered_for_as_long_as_its_there()
    {
        var input = Folder("in");
        var (path, away) = (Path.Combine(input, "a.csv"), Path.Combine(TestFolder, "a.csv"));
        await File.WriteAllTextAsync(path, "one");
        await using (var host = await StartAsync(LeaveInPlace(input)))
        {
            await AdvanceUntil(() => Log.Runs.Count == 1, TimeSpan.FromSeconds(1));
            await Settle(host);
        }

        // Longer than the history is kept, both between two starts and while it runs.
        Time.Advance(TimeSpan.FromDays(31));
        await using (await StartAsync(LeaveInPlace(input)))
        {
            await Days(40);
            Assert.Single(Log.Runs);

            // As when a network folder is empty for a day.
            File.Move(path, away);
            await Days(1);
            File.Move(away, path);
            await Days(1);
            Assert.Single(Log.Runs);

            // Gone for good, so it's forgotten, and the same file counts as new.
            File.Move(path, away);
            await Days(33);
            File.Move(away, path);
            await AdvanceUntil(() => Log.Runs.Count == 2, TimeSpan.FromSeconds(1));
        }

        async Task Days(int days)
        {
            for (var i = 0; i < days; i++)
            {
                Time.Advance(TimeSpan.FromDays(1));
                await Task.Delay(40);
            }
        }
    }

    [Fact]
    public async Task A_file_that_a_stop_cut_off_is_taken_again()
    {
        var (input, failed) = (Folder("in"), Folder("failed"));
        var path = Path.Combine(input, "a.csv");
        await File.WriteAllTextAsync(path, "one");
        Log.Hold = new TaskCompletionSource();
        await using (var host = await StartAsync(LeaveInPlace(input, failed)))
        {
            await AdvanceUntil(() => Log.Runs.Count == 1, TimeSpan.FromSeconds(1));

            // The time for shutting down is already up.
            await host.Host.StopAsync(new CancellationToken(canceled: true));
            Assert.Equal("Cancelled", Assert.Single(await History(host).GetRunsAsync("files", 10, default)).State);
        }

        Assert.True(File.Exists(path));
        Assert.Empty(Directory.GetFiles(failed));
        Log.Hold = null;
        await using var again = await StartAsync(LeaveInPlace(input, failed));
        await AdvanceUntil(() => Log.Runs.Count == 2, TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_replaced_during_its_run_is_taken_too(bool fails)
    {
        var (input, done) = (Folder("in"), Folder("done"));
        var path = Path.Combine(input, "a.csv");
        await File.WriteAllTextAsync(path, "old");
        var hold = Log.Hold = new TaskCompletionSource();
        Log.Fail = fails;
        await using var host = await StartAsync(h => h.AddJob("files", Recording).OnFileArrival(input, "*.csv", o =>
            (o.PollInterval, o.QuietFor, o.DoneFolder, o.FailedFolder) = (TimeSpan.FromSeconds(1), TimeSpan.Zero, done, done)));
        await AdvanceUntil(() => Log.Runs.Count == 1, TimeSpan.FromSeconds(1));

        await File.WriteAllTextAsync(path, "new and longer");
        (Log.Hold, Log.Fail) = (null, false);
        hold.SetResult();

        await AdvanceUntil(() => Log.Runs.Count == 2, TimeSpan.FromSeconds(1));
        await Eventually(() => Task.FromResult(Directory.GetFiles(done).Length == 1));
        Assert.Equal("new and longer", await File.ReadAllTextAsync(Directory.GetFiles(done).Single()));
        Assert.Empty(Directory.GetFiles(input));
    }

    [Fact]
    public async Task A_queued_run_that_cant_start_is_in_the_history()
    {
        await using var host = await StartAsync(h =>
        {
            h.AddJob("job", Recording).OnFailure("tell");
            h.AddJob("tell", Recording);
        });
        await using (var other = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Database}"))
        {
            // Without this table, no job can start.
            await other.OpenAsync();
            await using var command = other.CreateCommand();
            command.CommandText = "ALTER TABLE jobs RENAME TO away";
            await command.ExecuteNonQueryAsync();
        }

        var id = await host.Host.QueueRunAsync("job");

        await Eventually(async () => (await History(host).GetRunAsync(id, default))?.Run is { State: "Failed", Job: "job", Trigger: "queue" });
        Assert.Contains("no such table", (await History(host).GetRunAsync(id, default))!.Value.Run.Error);
        await Eventually(async () => (await History(host).GetRunsAsync("tell", 10, default)).Count == 1);
    }

    [Fact]
    public async Task The_last_success_is_kept_apart_for_other_data()
    {
        var pipeline = new PipelineBuilder("sales")
            .Step("region", "job.text", StepInput.From("$input.data.region"))
            .Step("record", "job.record", StepInput.Pipeline)
            .Returns("record")
            .Build();
        await using (var host = await StartAsync(h => h.AddJob("sales", pipeline).WithData("region", "West")))
        {
            Assert.Null(await LastSuccess(host, "North"));
            Time.Advance(TimeSpan.FromHours(1));
            Assert.Null(await LastSuccess(host, null));
            Time.Advance(TimeSpan.FromHours(1));
            Assert.Equal(Start.UtcDateTime, await LastSuccess(host, "North"));

            // The same data, given another way.
            Assert.Equal(Start.AddHours(1).UtcDateTime, await LastSuccess(host, "West", "REGION"));
        }

        // The job's own data changed, so it starts afresh.
        await using var changed = await StartAsync(h => h.AddJob("sales", pipeline).WithData("region", "East"));
        Assert.Null(await LastSuccess(changed, null));
        Assert.Equal(Start.AddHours(2).UtcDateTime, await LastSuccess(changed, "West"));

        async Task<DateTime?> LastSuccess(RunningHost host, string? region, string name = "region")
        {
            var result = await (region is null
                ? host.Host.RunNowAsync("sales")
                : host.Host.RunNowAsync("sales", new Dictionary<string, object?> { [name] = region }));
            Assert.True(result!.Succeeded);
            return Log.Runs.Last().LastSuccessAt;
        }
    }

    [Fact]
    public async Task A_second_copy_doesnt_start_and_leaves_the_first_alone()
    {
        Log.Hold = new TaskCompletionSource();
        await using (var first = await StartAsync(h => h.AddJob("job", Recording)))
        {
            var run = first.Host.RunNowAsync("job");
            await Eventually(() => Task.FromResult(!Log.Runs.IsEmpty));

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(h => h.AddJob("job", Recording)));
            Assert.Contains("another copy of the application", error.Message);

            Log.Hold.SetResult();
            await run;
            await History(first).FlushAsync(default);
            Assert.Equal("Succeeded", Assert.Single(await History(first).GetRunsAsync("job", 10, default)).State);
        }

        // Free again once the first has stopped.
        await using var next = await StartAsync(h => h.AddJob("job", Recording));
    }

    [Fact]
    public async Task Old_runs_are_deleted_while_the_application_runs()
    {
        await using var host = await StartAsync(h => h.AddJob("job", Recording));
        await host.Host.RunNowAsync("job");
        await History(host).FlushAsync(default);
        Assert.Single(await History(host).GetRunsAsync("job", 10, default));

        Time.Advance(TimeSpan.FromDays(31));
        await Eventually(async () => (await History(host).GetRunsAsync("job", 10, default)).Count == 0);
    }

    [Fact]
    public async Task Nothing_starts_if_the_setup_is_wrong()
    {
        var bad = new PipelineBuilder("bad").Step("x", "no.such.task").Build();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(h =>
        {
            h.AddJob("broken", bad).OnSchedule("* * * * *");
            h.AddJob("missing", Recording).OnFileArrival(Path.Combine(TestFolder, "nowhere"));
            h.AddJob("fine", Recording).OnSchedule("* * * * *");
        }));

        Assert.Contains("Job 'broken'", error.Message);
        Assert.Contains("no task type named 'no.such.task'", error.Message);
        Assert.Contains("Job 'missing'", error.Message);
        Assert.DoesNotContain("'fine'", error.Message);
        Assert.False(File.Exists(Database));
        Assert.Throws<ArgumentException>(() => new TaskEngineHostBuilderProbe().Job.OnSchedule("not cron"));
    }

    [Fact]
    public async Task Runs_that_were_going_when_the_engine_stopped_are_marked_interrupted()
    {
        Guid id;
        await using (var first = new SqliteRunHistory(Database, TimeSpan.FromDays(1), Time, NullLogger<SqliteRunHistory>.Instance))
        {
            Assert.Empty(await first.OpenAsync(default));
            await using var provider = Services(h => h.AddJob("job", Recording)).BuildServiceProvider();
            Log.Hold = new TaskCompletionSource();
            var engine = provider.GetRequiredService<TaskEngine>();
            engine.Start();
            var handle = engine.Submit(engine.CreatePipeline(Recording), new JobRun("job", "manual", Time.GetUtcNow().UtcDateTime, null, null));
            id = handle.Run.Id;
            await Eventually(() => Task.FromResult(!Log.Runs.IsEmpty));
            foreach (var (run, transition) in RecordingObserver.Replay(handle))
            {
                first.Record(run, transition);
            }

            first.RecordJob(id, "job", "manual");
            await first.FlushAsync(default);
            Log.Hold.SetResult();
        }

        await using var second = new SqliteRunHistory(Database, TimeSpan.FromDays(1), Time, NullLogger<SqliteRunHistory>.Instance);
        var interrupted = Assert.Single(await second.OpenAsync(default));
        Assert.Equal((id, "Interrupted", "job"), (interrupted.Id, interrupted.State, interrupted.Job));
        var (stored, steps) = (await second.GetRunAsync(id, default))!.Value;
        Assert.Equal("Interrupted", stored.State);
        Assert.Contains("stopped before the run ended", stored.Error);
        Assert.Equal("Interrupted", Assert.Single(steps).State);
    }

    [Fact]
    public async Task Old_runs_are_deleted()
    {
        await using (var host = await StartAsync(h => h.AddJob("job", Recording)))
        {
            await host.Host.RunNowAsync("job");
        }

        Time.Advance(TimeSpan.FromDays(8));
        await using var later = new SqliteRunHistory(Database, TimeSpan.FromDays(7), Time, NullLogger<SqliteRunHistory>.Instance);
        await later.OpenAsync(default);
        Assert.Empty(await later.GetRunsAsync(null, 10, default));
        Assert.NotNull(await later.GetJobAsync("job", default));
    }

    [Fact]
    public async Task Jobs_can_come_from_configuration()
    {
        var pipeline = Path.Combine(TestFolder, "record.json");
        await File.WriteAllTextAsync(pipeline, """
            { "name": "record", "steps": [{ "id": "record", "task": "job.record", "input": { "from": "$input" } }], "output": "record" }
            """);
        var input = Folder("in");

        await using var host = await StartAsync(h => h.AddJobs(Config(
            ("0:name", "nightly"), ("0:pipeline", "record.json"), ("0:schedule", "0 3 * * *"), ("0:timeZone", "UTC"),
            ("1:name", "incoming"), ("1:pipeline", pipeline), ("1:folder", input), ("1:pattern", "*.csv")), TestFolder));

        Assert.Equal(["nightly", "incoming"], host.Host.Runners.Select(r => r.Job.Name));
        Assert.Equal("record", (await host.Host.RunNowAsync("nightly"))!.GetOutput<string>() is "nightly" ? "record" : "");
        Assert.Throws<InvalidOperationException>(() => Services(h => h.AddJobs(Config(("0:name", "x"), ("0:pipeline", "p.json"), ("0:schedule", "* * * * *"), ("0:shedule", "typo")))));
        Assert.Contains("needs a name and a pipeline", Assert.Throws<ArgumentException>(() => Services(h => h.AddJobs(Config(("0:name", "x"), ("0:schedule", "* * * * *"))))).Message);
        Assert.Contains("'alsoIfSkipped' needs 'onFailure'", Assert.Throws<ArgumentException>(() => Services(h => h.AddJobs(Config(("0:name", "x"), ("0:pipeline", "p.json"), ("0:alsoIfSkipped", "true"))))).Message);
        Assert.Contains("'ids' must be a single value", Assert.Throws<ArgumentException>(() => Services(h => h.AddJobs(Config(("0:name", "x"), ("0:pipeline", "p.json"), ("0:data:ids:0", "1"))))).Message);
        Assert.Contains("no time zone", Assert.Throws<ArgumentException>(() => Services(h => h.AddJobs(Config(("0:name", "x"), ("0:pipeline", "p.json"), ("0:schedule", "* * * * *"), ("0:timeZone", "Mars/Olympus"))))).Message);
        Assert.Contains("already a job", Assert.Throws<ArgumentException>(() => Services(h =>
        {
            h.AddJob("a", Recording);
            h.AddJob("A", Recording);
        })).Message);
        Assert.Contains("run history", Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddTaskEngineHost(_ => { })).Message);
    }

    [Fact]
    public async Task A_job_gets_its_own_values_and_those_given_at_the_start()
    {
        await using var host = await StartAsync(h =>
        {
            h.AddJob("west", Data("region", "job.text")).WithData("Region", "West").OnSchedule("*/5 * * * *", TimeZoneInfo.Utc);
            h.AddJob("any", Data("region", "job.text"));
            h.AddJob("count", Data("count", "job.double")).WithData("count", 4);
        });

        Assert.Equal("West", (await host.Host.RunNowAsync("west"))!.GetOutput<string>());
        Assert.Equal("East", (await Given("west", ("REGION", "East"))).GetOutput<string>());
        Assert.Equal("North", (await Given("any", ("region", "North"))).GetOutput<string>());
        Assert.Equal(8, (await host.Host.RunNowAsync("count"))!.GetOutput<int>());

        // As a web request's JSON gives it.
        Assert.Equal(10, (await Given("count", ("count", JsonSerializer.SerializeToElement(5)))).GetOutput<int>());

        Assert.Contains("has no member 'region'", (await Assert.ThrowsAsync<ArgumentException>(() => host.Host.RunNowAsync("any"))).Message);
        Assert.Contains("'regoin' isn't used", (await Assert.ThrowsAsync<ArgumentException>(() => Given("west", ("regoin", "East")))).Message);
        Assert.Contains("which takes System.Int32", (await Assert.ThrowsAsync<ArgumentException>(() => Given("count", ("count", "many")))).Message);
        Assert.Contains("which takes System.Int32", (await Assert.ThrowsAsync<ArgumentException>(() => host.Host.QueueRunAsync("count", new Dictionary<string, object?> { ["count"] = "many" }))).Message);

        async Task<TaskRunResult> Given(string job, params (string Name, object? Value)[] data) =>
            (await host.Host.RunNowAsync(job, data.ToDictionary(d => d.Name, d => d.Value)))!;
    }

    [Fact]
    public async Task Values_from_configuration_become_the_type_the_steps_need()
    {
        foreach (var (name, task) in new[] { ("count", "job.double"), ("code", "job.text") })
        {
            await File.WriteAllTextAsync(Path.Combine(TestFolder, $"{name}.json"), $$"""
                { "name": "{{name}}", "steps": [{ "id": "it", "task": "{{task}}", "input": { "from": "$input.data.{{name}}" } }], "output": "it" }
                """);
        }

        await using var host = await StartAsync(h => h.AddJobs(Config(
            ("0:name", "count"), ("0:pipeline", "count.json"), ("0:data:count", "21"),
            ("1:name", "code"), ("1:pipeline", "code.json"), ("1:data:code", "007"), ("1:queueLimit", "2"), ("1:onFailure", "count")), TestFolder));

        Assert.Equal(42, (await host.Host.RunNowAsync("count"))!.GetOutput<int>());
        Assert.Equal("007", (await host.Host.RunNowAsync("code"))!.GetOutput<string>());
        Assert.Equal((2, "count"), (host.Host.Runners[1].Job.QueueLimit, host.Host.Runners[1].Job.FailureJob));
    }

    [Fact]
    public async Task Data_that_doesnt_fit_stops_the_start()
    {
        await File.WriteAllTextAsync(Path.Combine(TestFolder, "count.json"), """
            { "name": "count", "steps": [{ "id": "it", "task": "job.double", "input": { "from": "$input.data.count" } }] }
            """);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(h =>
        {
            h.AddJobs(Config(("0:name", "text"), ("0:pipeline", "count.json"), ("0:data:count", "many")), TestFolder);
            h.AddJob("type", Data("count", "job.double")).WithData("count", "5");
            h.AddJob("unused", Data("count", "job.double")).WithData("cuont", 5);
            h.AddJob("scheduled", Data("count", "job.double")).OnSchedule("* * * * *");
            h.AddJob("started", Data("count", "job.double"));
            h.AddJob("lonely", Recording).OnFailure("nobody");
        }));

        Assert.Contains("Job 'text': Data 'count': 'many' can't be read as System.Int32.", error.Message);
        Assert.Contains("Job 'type': Pipeline 'data' passes $input.data.count", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Job 'unused': Data 'cuont' isn't used", error.Message);
        Assert.Contains("Job 'scheduled': ", error.Message);
        Assert.Contains("Job 'lonely': There's no job 'nobody'", error.Message);

        // The application can still give this one its data.
        Assert.DoesNotContain("'started'", error.Message);
        Assert.Throws<ArgumentException>(() => new TaskEngineHostBuilderProbe().Job.OnFailure("PROBE"));
        Assert.Throws<ArgumentException>(() => new TaskEngineHostBuilderProbe().Job.WithData("a", 1).WithData("A", 2));
    }

    [Fact]
    public async Task Queued_runs_go_one_after_another_up_to_a_limit()
    {
        Log.Hold = new TaskCompletionSource();
        await using var host = await StartAsync(h => h.AddJob("line", Recording).WithQueueLimit(2).OnSchedule("0 2 * * *", TimeZoneInfo.Utc));
        var runner = host.Host.Runners.Single();

        var first = await Queue(1);
        await Eventually(() => Task.FromResult(Log.Runs.Count == 1 && runner.WaitingCount == 0));
        var (second, third) = (await Queue(2), await Queue(3));
        var full = await Assert.ThrowsAsync<JobQueueFullException>(() => Queue(4));

        Assert.Equal("line", full.Job);
        Assert.Equal(2, runner.WaitingCount);
        Assert.Equal(("Waiting", "queue"), (runner.FindWaiting(third)!.State, runner.FindWaiting(third)!.Trigger));

        // The job is busy, so whoever wants it now is told so.
        Assert.Null(await host.Host.RunNowAsync("line").WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Single(Log.Runs);

        Log.Hold.SetResult();
        await Eventually(() => Task.FromResult(Log.Runs.Count == 3 && !runner.IsRunning));
        Assert.Equal([1, 2, 3], Log.Runs.Select(r => r.Data["n"]));
        Assert.All(Log.Runs, r => Assert.Equal("queue", r.Trigger));
        await History(host).FlushAsync(default);
        var history = await History(host).GetRunsAsync("line", 10, default);
        Assert.Equal(new[] { first, second, third }.Order(), history.Select(r => r.Id).Order());
        Assert.All(history, r => Assert.Equal(("Succeeded", "queue"), (r.State, r.Trigger)));
        await Assert.ThrowsAsync<ArgumentException>(() => host.Host.QueueRunAsync("nope"));

        Task<Guid> Queue(int n) => host.Host.QueueRunAsync("LINE", new Dictionary<string, object?> { ["n"] = n });
    }

    [Fact]
    public async Task A_failed_run_in_the_line_doesnt_hold_up_the_next()
    {
        Log.Fail = true;
        await using var host = await StartAsync(h => h.AddJob("line", Recording));

        await host.Host.QueueRunAsync("line");
        await host.Host.QueueRunAsync("line");

        await Eventually(() => Task.FromResult(Log.Runs.Count == 2));
    }

    [Fact]
    public async Task A_failed_job_is_told_about_by_another()
    {
        Log.FailingJobs.Add("nightly");
        await using var host = await StartAsync(h =>
        {
            h.AddJob("nightly", Recording).OnFailure("alert");
            h.AddJob("alert", Recording);
        });

        var failed = await host.Host.QueueRunAsync("nightly");
        await Eventually(() => Task.FromResult(Log.Runs.Count == 2));

        var alert = Log.Runs.Last();
        Assert.Equal(("alert", "failure"), (alert.Job, alert.Trigger));
        var failure = alert.Failure!;
        Assert.Equal(("nightly", "failed", "record", failed, Start.UtcDateTime), (failure.Job, failure.Reason, failure.Step, failure.RunId, failure.At));
        Assert.Contains("Told to fail.", failure.Error);
        Assert.Null(Log.Runs.First().Failure);
        Assert.False((await host.Host.RunNowAsync("nightly"))!.Succeeded);
        await Eventually(() => Task.FromResult(Log.Runs.Count(r => r.Job == "alert") == 2));
    }

    [Fact]
    public async Task Jobs_that_tell_each_other_about_failures_dont_go_on_forever()
    {
        Log.Fail = true;
        await using var host = await StartAsync(h =>
        {
            h.AddJob("a", Recording).OnFailure("b");
            h.AddJob("b", Recording).OnFailure("a");
        });

        await host.Host.RunNowAsync("a");
        await Eventually(() => Task.FromResult(Log.Runs.Count == 2));
        await Settle(host);
        await Task.Delay(300);

        Assert.Equal(["a", "b"], Log.Runs.Select(r => r.Job));
    }

    [Fact]
    public async Task Skipped_runs_are_told_about_if_asked()
    {
        var hold = Log.Hold = new TaskCompletionSource();
        await using var host = await StartAsync(h =>
        {
            h.AddJob("slow", Recording).OnSchedule("* * * * *", TimeZoneInfo.Utc).OnFailure("alert", alsoIfSkipped: true);
            h.AddJob("quiet", Recording).OnSchedule("0 5 * * *", TimeZoneInfo.Utc).OnFailure("alert");
            h.AddJob("alert", Recording);
        });

        await AdvanceUntil(() => Log.Runs.Count == 1, TimeSpan.FromMinutes(1));
        Time.Advance(TimeSpan.FromMinutes(3));
        Log.Hold = null;
        hold.SetResult();
        await Eventually(() => Task.FromResult(Log.Runs.Any(r => r.Job == "alert")));

        var failure = Log.Runs.Single(r => r.Job == "alert").Failure!;
        Assert.Equal(("slow", "skipped", Start.AddMinutes(2).UtcDateTime), (failure.Job, failure.Reason, failure.At));
        Assert.StartsWith("3 runs, the first due at 2026-03-01 00:02:00 UTC, were skipped", failure.Error);
    }

    [Theory]
    [InlineData(true, false, "alert")]
    [InlineData(false, false, null)]
    [InlineData(true, true, "nightly")]
    public async Task Missed_runs_are_told_about_if_asked_and_not_made_up(bool alsoIfSkipped, bool runMissed, string? runs)
    {
        await using (await StartAsync(Jobs))
        {
            await AdvanceUntil(() => Log.Runs.Count == 1, TimeSpan.FromHours(2));
        }

        Time.Advance(TimeSpan.FromDays(2));
        await using var second = await StartAsync(Jobs);
        if (runs is null)
        {
            await Task.Delay(300);
        }
        else
        {
            await Eventually(() => Task.FromResult(Log.Runs.Count == 2));
        }

        await Task.Delay(100);
        Assert.Equal(runs is null ? [] : [runs], Log.Runs.Skip(1).Select(r => r.Job));
        if (runs == "alert")
        {
            var failure = Log.Runs.Last().Failure!;
            Assert.Equal(("nightly", "missed", Start.AddHours(26).UtcDateTime), (failure.Job, failure.Reason, failure.At));
        }

        void Jobs(TaskEngineHostBuilder h)
        {
            h.AddJob("nightly", Recording).OnSchedule("0 2 * * *", TimeZoneInfo.Utc, runMissed).OnFailure("alert", alsoIfSkipped);
            h.AddJob("alert", Recording);
        }
    }

    [Fact]
    public async Task The_status_api_shows_jobs_and_runs_to_this_computer_only()
    {
        var port = FreePort();
        await using var host = await StartAsync(h =>
        {
            h.AddJob("nightly", Recording).OnSchedule("0 2 * * *", TimeZoneInfo.Utc);
            h.AddStatusApi(port);
        });
        await host.Host.RunNowAsync("nightly");
        await History(host).FlushAsync(default);
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        using var status = JsonDocument.Parse(await client.GetStringAsync("/status"));
        Assert.Equal("Running", status.RootElement.GetProperty("engine").GetString());
        var job = status.RootElement.GetProperty("jobs")[0];
        Assert.Equal("nightly", job.GetProperty("name").GetString());
        Assert.Equal(Start.AddHours(2).UtcDateTime, job.GetProperty("nextRunAt").GetDateTime());
        Assert.Equal("Succeeded", job.GetProperty("lastRun").GetProperty("state").GetString());
        var id = job.GetProperty("lastRun").GetProperty("id").GetGuid();

        using var runs = JsonDocument.Parse(await client.GetStringAsync("/runs?job=nightly"));
        Assert.Equal(id, runs.RootElement[0].GetProperty("id").GetGuid());
        using var run = JsonDocument.Parse(await client.GetStringAsync($"/runs/{id}"));
        Assert.Equal("record", run.RootElement.GetProperty("steps")[0].GetProperty("stepId").GetString());
        Assert.Equal("manual", run.RootElement.GetProperty("run").GetProperty("trigger").GetString());
        Assert.NotEqual(JsonValueKind.Null, run.RootElement.GetProperty("run").GetProperty("startedAt").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, run.RootElement.GetProperty("steps")[0].GetProperty("startedAt").ValueKind);

        // A run that waits in line can be asked about from the moment its id is known.
        Log.Hold = new TaskCompletionSource();
        await host.Host.QueueRunAsync("nightly");
        await Eventually(() => Task.FromResult(Log.Runs.Count == 2));
        var waitingId = await host.Host.QueueRunAsync("nightly");
        Assert.Equal("Waiting", await StateAsync(waitingId));
        using (var busy = JsonDocument.Parse(await client.GetStringAsync("/status")))
        {
            Assert.Equal(1, busy.RootElement.GetProperty("jobs")[0].GetProperty("waiting").GetInt32());
        }

        Log.Hold.SetResult();
        await Eventually(async () => await StateAsync(waitingId) == "Succeeded");

        async Task<string?> StateAsync(Guid runId)
        {
            using var found = JsonDocument.Parse(await client.GetStringAsync($"/runs/{runId}"));
            return found.RootElement.GetProperty("run").GetProperty("state").GetString();
        }

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/runs/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await client.PostAsync("/status", null)).StatusCode);
        using var rebound = new HttpRequestMessage(HttpMethod.Get, "/status") { Headers = { Host = "attacker.example" } };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(rebound)).StatusCode);
        using var named = new HttpClient();
        Assert.Equal(HttpStatusCode.OK, (await named.GetAsync($"http://localhost:{port}/status")).StatusCode);
    }

    [Fact]
    public async Task A_task_that_stops_the_engine_stops_the_application()
    {
        try
        {
            var stopping = new PipelineBuilder("stop").Step("stop", "job.stop-engine").Build();
            await using var host = await StartAsync(
                h => h.AddJob("stop", stopping),
                engine => engine.ConfigureTask("job.stop-engine", p => p.OnFailure = FailureAction.StopEngine));

            await host.Host.RunNowAsync("stop");

            var lifetime = host.Provider.GetRequiredService<IHostApplicationLifetime>();
            await Eventually(() => Task.FromResult(lifetime.ApplicationStopping.IsCancellationRequested));
            Assert.Equal(1, Environment.ExitCode);
        }
        finally
        {
            Environment.ExitCode = 0;
        }
    }

    [Fact]
    public async Task An_agent_service_runs_tasks_for_an_engine_and_leaves_when_stopped()
    {
        var (key, hash) = AgentKeys.New();
        await using var server = AgentServerEngine(hash);
        var engine = server.GetRequiredService<TaskEngine>();
        await using var agent = AgentService(engine, key);
        var service = agent.GetRequiredService<IHostedService>();
        await service.StartAsync(default);

        var result = await engine.Submit("agent.shout", "hello").Completion.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("HELLO!", result.GetOutput<string>());
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await service.StopAsync(limit.Token);
        await Eventually(() => Task.FromResult(engine.Agents.Count == 0));
        Assert.False(agent.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);
    }

    [Fact]
    public async Task An_agent_service_that_the_server_rejects_stops_the_application()
    {
        try
        {
            var (_, hash) = AgentKeys.New();
            await using var server = AgentServerEngine(hash);
            await using var agent = AgentService(server.GetRequiredService<TaskEngine>(), AgentKeys.New().Key);
            var service = agent.GetRequiredService<IHostedService>();
            await service.StartAsync(default);

            var lifetime = agent.GetRequiredService<IHostApplicationLifetime>();
            await Eventually(() => Task.FromResult(lifetime.ApplicationStopping.IsCancellationRequested));
            Assert.Equal(1, Environment.ExitCode);
            await service.StopAsync(default);
        }
        finally
        {
            Environment.ExitCode = 0;
        }
    }

    private static ServiceProvider AgentServerEngine(string keyHash)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddUltimateTaskEngine(engine =>
        {
            engine.AddTask<ShoutTask>(policy => policy.Worker = WorkerKind.Agent);
            engine.Options.AgentServer = new AgentServerOptions
            {
                Address = IPAddress.Loopback,
                Port = 0,
                Certificate = AgentServerCertificate,
            }.AddAgent("hosted", keyHash);
        });
        var provider = services.BuildServiceProvider();
        provider.GetRequiredService<TaskEngine>().Start();
        return provider;
    }

    private static ServiceProvider AgentService(TaskEngine server, string key)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostApplicationLifetime, Lifetime>();
        services.AddUltimateTaskEngine(engine => engine.AddTask<ShoutTask>());
        services.AddTaskAgentService(agent =>
        {
            agent.Server = "127.0.0.1";
            agent.Port = server.AgentServerPort!.Value;
            agent.ServerFingerprint = AgentCertificates.Fingerprint(AgentServerCertificate);
            agent.AgentId = "hosted";
            agent.Key = key;
        });
        return services.BuildServiceProvider();
    }
}
