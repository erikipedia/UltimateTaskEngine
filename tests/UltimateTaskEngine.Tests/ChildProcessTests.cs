using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using UltimateTaskEngine.Tasks;
using UltimateTaskEngine.TestWorker;
using static UltimateTaskEngine.TaskRunState;

namespace UltimateTaskEngine.Tests;

/// <summary>Runs tasks in real processes, and lets them crash for real.</summary>
public class ChildProcessTests
{
    internal static readonly string TestWorkerPath = Path.Combine(
        AppContext.BaseDirectory, "UltimateTaskEngine.TestWorker" + (OperatingSystem.IsWindows() ? ".exe" : string.Empty));

    [Fact]
    public async Task Data_survives_the_trip_to_another_process_and_back()
    {
        await using var fixture = Start();
        var parcel = new Parcel("Grüße \"x\"\n\0", (3, 4), [0.1, double.NaN, double.PositiveInfinity], DateTimeOffset.UnixEpoch);

        var result = (await fixture.RunAsync("child.echo", parcel)).GetOutput<Parcel>();

        Assert.Equal(parcel with { Weights = [] }, result with { Weights = [] });
        Assert.Equal(parcel.Weights, result.Weights);
        Assert.Null((await fixture.RunAsync("child.echo", null)).GetOutput<Parcel?>());
    }

    [Fact]
    public async Task One_healthy_process_does_run_after_run()
    {
        await using var fixture = Start();

        var handle = fixture.Engine.Submit("child.who-am-i", None.Value);
        var first = (await handle.Completion.WaitAsync(EngineFixture.Limit)).GetOutput<Identity>();
        var second = (await fixture.RunAsync("child.who-am-i", None.Value)).GetOutput<Identity>();

        Assert.NotEqual(Environment.ProcessId, first.ProcessId);
        Assert.Equal(first.ProcessId, second.ProcessId);
        Assert.Equal((handle.Run.Id, "child.who-am-i", 1), (first.RunId, first.TaskType, first.Attempt));
        Assert.Equal([Queued, Assigned, Running, Succeeded], handle.Run.History.Select(h => h.To));

        await fixture.Engine.StopAsync().WaitAsync(EngineFixture.Limit);
        Assert.False(IsRunning(first.ProcessId));
    }

    [Fact]
    public async Task Pipeline_steps_can_run_in_either_place()
    {
        await using var fixture = Start();

        var handle = fixture.Submit(new PipelineBuilder("mixed")
            .Step("text", "child.long-text", StepInput.Pipeline)
            .Step("words", "toy.word-count", StepInput.From("text"))
            .Step("who", "child.who-am-i", null, "words")
            .Returns("who"), 10);
        var identity = (await handle.Completion.WaitAsync(EngineFixture.Limit)).GetOutput<Identity>();

        Assert.Equal((handle.Run.Id, "who", handle.Run.CreatedAt), (identity.ParentRunId, identity.StepId, identity.RunStartedAt));
    }

    [Fact]
    public async Task Standard_task_works_in_another_process()
    {
        await using var fixture = Start();
        var table = new Table([new Column("price", ColumnType.Decimal), new Column("day", ColumnType.Date)], [[1.50m, null], [2m, new DateOnly(2026, 1, 2)]]);

        var result = await fixture.RunAsync(
            "table.filter", new FilterInput(table, [new FilterCondition("day", FilterOperator.Equals, new DateOnly(2026, 1, 2))]));

        Assert.Equal(table.Rows[1], Assert.Single(result.GetOutput<Table>().Rows));
        Assert.Contains(fixture.Log.Entries, e => e.Message.StartsWith("Worker process", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Large_data_gets_through_and_too_large_is_a_clear_failure()
    {
        await using var fixture = Start();

        Assert.Equal(5_000_000, (await fixture.RunAsync("child.long-text", 5_000_000)).GetOutput<string>().Length);
        var tooLarge = await fixture.RunAsync("child.long-text", MessageConnection.MaxMessageBytes);

        Assert.Equal(Failed, tooLarge.State);
        Assert.Contains("too large", tooLarge.Error!.Message);
        Assert.True((await fixture.RunAsync("child.who-am-i", None.Value)).Succeeded);
    }

    [Fact]
    public async Task Exception_arrives_with_its_whole_story()
    {
        await using var fixture = Start();

        var result = await fixture.RunAsync("child.throw", "Disk trouble.");

        Assert.Equal(Failed, result.State);
        var error = Assert.IsType<RemoteTaskException>(result.Error);
        Assert.Equal(("Disk trouble.", "System.IO.IOException"), (error.Message, error.OriginalType));
        Assert.Contains("The cause.", error.ToString());
        Assert.Contains("ChildThrowTask.ExecuteAsync", error.ToString());
        Assert.Equal(CannotExecute, (await fixture.RunAsync("child.not-ready", None.Value)).State);
    }

    [Fact]
    public async Task Log_entries_reach_the_engines_log()
    {
        await using var fixture = Start();

        await fixture.RunAsync("child.log", None.Value);

        var warning = Assert.Single(fixture.Log.Entries, e => e.Message.StartsWith("Task 7 says hello.", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("Inner trouble.", warning.Message);
        Assert.Contains(fixture.Log.Entries, e => e is { Level: LogLevel.Information, Message: "Injected hello." });
        await EngineFixture.UntilAsync(() => fixture.Log.Entries.Any(
            e => e.Level == LogLevel.Debug && e.Message.EndsWith("wrote: Console hello.", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Crashed_process_fails_its_run_and_is_replaced()
    {
        await using var fixture = Start();

        var lost = await fixture.RunAsync("child.exit", 99);

        Assert.Equal(WorkerLost, lost.State);
        var error = Assert.IsType<WorkerLostException>(lost.Error);
        Assert.Equal(3, error.ExitCode);
        Assert.Contains("Last words.", error.Message);
        Assert.True((await fixture.RunAsync("child.who-am-i", None.Value)).Succeeded);
    }

    [Fact]
    public async Task Worker_program_without_the_engines_retry_filter_is_refused()
    {
        // The filter is called in the worker, so leaving it out there would silently change what's retried.
        await using var fixture = Start(engine => engine.ConfigureTask("child.exit", p => p.RetryWhen = _ => false));

        var result = await fixture.RunAsync("child.exit", 1);

        Assert.Equal(WorkerLost, result.State);
        Assert.Contains("'child.exit'", result.Error!.Message);
    }

    [Fact]
    public async Task Crash_is_retried_until_it_works()
    {
        await using var fixture = Start(engine => engine.ConfigureTask("child.exit", p =>
        {
            p.MaxAttempts = 3;
            p.RetryDelay = TimeSpan.Zero;
        }));

        var handle = fixture.Engine.Submit("child.exit", 3);

        Assert.True((await handle.Completion.WaitAsync(EngineFixture.Limit)).Succeeded);
        Assert.Equal(3, handle.Run.Attempts);
    }

    [Fact]
    public async Task Engine_survives_a_stack_overflow()
    {
        await using var fixture = Start();

        var result = await fixture.RunAsync("child.stack-overflow", 0);

        Assert.Equal(WorkerLost, result.State);

        // With the whole message, because this once failed on a build server without showing why.
        var message = result.Error!.Message;
        Assert.True(message.Contains("overflow", StringComparison.OrdinalIgnoreCase), message);
    }

    [Fact]
    public async Task The_reason_for_a_crash_is_kept_however_long_its_stack_trace_is()
    {
        await using var fixture = Start();

        var result = await fixture.RunAsync("child.long-last-words", None.Value);

        Assert.Equal(WorkerLost, result.State);
        Assert.Contains("The reason.", result.Error!.Message);
        Assert.Contains("Frame99", result.Error.Message);
        Assert.DoesNotContain("Frame50", result.Error.Message);
    }

    [Fact]
    public async Task Task_that_eats_all_memory_is_contained()
    {
        await using var fixture = Start(engine => engine.Options.WorkerProcesses.MemoryLimit = 100 * 1024 * 1024);
        var before = (await fixture.RunAsync("child.who-am-i", None.Value)).GetOutput<Identity>().ProcessId;

        var result = await fixture.RunAsync("child.memory-eater", None.Value);

        Assert.Equal(OutOfMemory, result.State);
        var after = (await fixture.RunAsync("child.who-am-i", None.Value)).GetOutput<Identity>().ProcessId;
        Assert.NotEqual(before, after);
        Assert.False(IsRunning(before));
    }

    [Fact]
    public async Task Process_is_replaced_after_its_number_of_tasks()
    {
        await using var fixture = Start(engine => engine.Options.WorkerProcesses.MaxTasksPerProcess = 2);

        var ids = new List<int>();
        for (var i = 0; i < 5; i++)
        {
            ids.Add((await fixture.RunAsync("child.who-am-i", None.Value)).GetOutput<Identity>().ProcessId);
        }

        Assert.Equal((ids[0], ids[2]), (ids[1], ids[3]));
        Assert.Equal(3, ids.Distinct().Count());
        await EngineFixture.UntilAsync(() => !IsRunning(ids[0]) && !IsRunning(ids[2]));
        Assert.True(IsRunning(ids[4]));
        Assert.DoesNotContain(fixture.Log.Entries, e => e.Level >= LogLevel.Warning);

        await fixture.Engine.StopAsync().WaitAsync(EngineFixture.Limit);
        Assert.False(IsRunning(ids[4]));
    }

    [Fact]
    public async Task Stopping_waits_for_processes_that_are_being_replaced()
    {
        await using var fixture = Start(engine => engine.Options.WorkerProcesses.MaxTasksPerProcess = 1);

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => fixture.RunAsync("child.who-am-i", None.Value)));
        await fixture.Engine.StopAsync().WaitAsync(EngineFixture.Limit);

        var ids = results.Select(r => r.GetOutput<Identity>().ProcessId).ToList();
        Assert.Equal(4, ids.Distinct().Count());
        Assert.All(ids, id => Assert.False(IsRunning(id)));
    }

    [Fact]
    public async Task Cooperative_task_is_cancelled_without_losing_its_process()
    {
        await using var fixture = Start();
        var before = (await fixture.RunAsync("child.who-am-i", None.Value)).GetOutput<Identity>().ProcessId;

        var handle = fixture.Engine.Submit("child.polite", None.Value);
        await EngineFixture.UntilAsync(() => handle.Run.State == Running);
        handle.Cancel();

        Assert.Equal(Cancelled, (await handle.Completion.WaitAsync(EngineFixture.Limit)).State);
        Assert.Equal(before, (await fixture.RunAsync("child.who-am-i", None.Value)).GetOutput<Identity>().ProcessId);
    }

    [Fact]
    public async Task Blocked_task_is_killed_at_its_time_limit_and_retried()
    {
        await using var fixture = Start(engine =>
        {
            engine.Options.MaxConcurrentTasks = 1;
            engine.Options.CancellationGracePeriod = TimeSpan.FromMilliseconds(100);
            engine.ConfigureTask("child.blocker", p =>
            {
                p.Timeout = TimeSpan.FromSeconds(2);
                p.MaxAttempts = 2;
                p.RetryDelay = TimeSpan.Zero;
            });
        });

        var handle = fixture.Engine.Submit("child.blocker", None.Value);
        var next = fixture.Engine.Submit("child.who-am-i", None.Value);

        Assert.Equal(TimedOut, (await handle.Completion.WaitAsync(EngineFixture.Limit)).State);
        Assert.Equal(2, handle.Run.History.Count(h => h.To == Running));
        Assert.True((await next.Completion.WaitAsync(EngineFixture.Limit)).Succeeded);
        var blocked = BlockedProcesses(fixture);
        Assert.Equal(2, blocked.Distinct().Count());
        Assert.All(blocked, id => Assert.False(IsRunning(id)));
    }

    [Fact]
    public async Task Blocked_process_that_cant_be_ended_is_not_tried_again()
    {
        var kills = 0;
        await using var fixture = Start(engine =>
        {
            engine.Options.CancellationGracePeriod = TimeSpan.FromMilliseconds(100);
            engine.Options.WorkerProcesses.EndProcess = process =>
            {
                // The first time, the operating system doesn't do it.
                if (Interlocked.Increment(ref kills) > 1)
                {
                    process.Kill(entireProcessTree: true);
                }
            };
            engine.ConfigureTask("child.blocker", p =>
            {
                p.Timeout = TimeSpan.FromSeconds(2);
                p.MaxAttempts = 3;
                p.RetryDelay = TimeSpan.Zero;
            });
        });

        // Its process is ready first, so that the time limit can't pass while it's still starting. That may be tried again.
        await fixture.RunAsync("child.echo", null);

        var handle = fixture.Engine.Submit("child.blocker", None.Value);
        var result = await handle.Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(TimedOut, result.State);
        Assert.Equal(1, handle.Run.Attempts);
        Assert.Contains("may still be running", Assert.IsType<WorkerLostException>(result.Error!.InnerException).Message);
        Assert.False(IsRunning(Assert.Single(BlockedProcesses(fixture))));
    }

    [Fact]
    public async Task Stop_kills_blocked_processes_and_still_ends_cleanly()
    {
        await using var fixture = Start(engine => engine.Options.CancellationGracePeriod = TimeSpan.FromMilliseconds(100));
        var handle = fixture.Engine.Submit("child.blocker", None.Value);
        await EngineFixture.UntilAsync(() => BlockedProcesses(fixture).Length > 0);

        await fixture.Engine.StopAsync(new CancellationToken(canceled: true)).WaitAsync(EngineFixture.Limit);

        Assert.Equal(Cancelled, handle.Run.State);
        Assert.False(IsRunning(Assert.Single(BlockedProcesses(fixture))));
    }

    [Fact]
    public async Task Frozen_process_is_found_by_health_checks()
    {
        await using var fixture = Start(
            engine =>
            {
                engine.Options.WorkerProcesses.HealthCheckInterval = TimeSpan.FromMilliseconds(50);
                engine.Options.WorkerProcesses.MaxMissedHealthChecks = 2;
            },
            "mute");

        var result = await fixture.RunAsync("child.polite", None.Value);

        Assert.Equal(WorkerLost, result.State);
        Assert.Contains("2 health checks", result.Error!.Message);
    }

    [Fact]
    public async Task Health_checks_leave_a_busy_process_alone()
    {
        await using var fixture = Start(engine =>
        {
            engine.Options.CancellationGracePeriod = TimeSpan.FromMilliseconds(100);
            engine.Options.WorkerProcesses.HealthCheckInterval = TimeSpan.FromMilliseconds(250);
            engine.Options.WorkerProcesses.MaxMissedHealthChecks = 4;
            engine.ConfigureTask("child.blocker", p => p.Timeout = TimeSpan.FromSeconds(4));
        });

        Assert.Equal(TimedOut, (await fixture.RunAsync("child.blocker", None.Value)).State);
    }

    [Theory]
    [InlineData("silent", "within 00:00:02")]
    [InlineData("garbage", "can't be")]
    [InlineData("empty", "'child.echo'")]
    [InlineData("forgetful", "WorkerProcess.IsCurrent")]
    public async Task Unusable_worker_program_is_a_clear_failure(string mode, string explanation)
    {
        await using var fixture = Start(
            engine => engine.Options.WorkerProcesses.StartTimeout = TimeSpan.FromSeconds(mode == "silent" ? 2 : 30), mode);

        var result = await fixture.RunAsync("child.who-am-i", None.Value);

        Assert.Equal(WorkerLost, result.State);
        Assert.Contains(explanation, result.Error!.Message);
    }

    [Fact]
    public async Task Missing_worker_program_is_a_clear_failure()
    {
        await using var fixture = Start(engine => engine.Options.WorkerProcesses.FileName = TestWorkerPath + ".missing");

        var result = await fixture.RunAsync("child.who-am-i", None.Value);

        Assert.Equal(WorkerLost, result.State);
        Assert.Contains(".missing", result.Error!.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Application_can_be_its_own_worker(bool throughDotnet)
    {
        var start = throughDotnet
            ? new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "UltimateTaskEngine.TestWorker.dll"), "child.who-am-i"])
            : new ProcessStartInfo(TestWorkerPath, ["child.who-am-i"]);
        using var application = StartApplication(start);

        var output = await application.StandardOutput.ReadToEndAsync().WaitAsync(EngineFixture.Limit);
        await application.WaitForExitAsync().WaitAsync(EngineFixture.Limit);

        var ids = Regex.Match(output, @"^(\d+) (\d+)\r?$", RegexOptions.Multiline);
        Assert.True(ids.Success, output);
        Assert.NotEqual(ids.Groups[1].Value, ids.Groups[2].Value);
        Assert.Equal(0, application.ExitCode);
    }

    [Fact]
    public async Task Worker_ends_itself_when_its_engine_is_killed()
    {
        using var application = StartApplication(new ProcessStartInfo(TestWorkerPath, ["child.blocker"]));
        var worker = 0;
        while (worker == 0)
        {
            var line = await application.StandardOutput.ReadLineAsync().WaitAsync(EngineFixture.Limit);
            Assert.NotNull(line);
            worker = Regex.Match(line, @"^Blocking (\d+)$") is { Success: true } match ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        }

        Assert.True(IsRunning(worker));

        // Only the engine's process, not the worker.
        application.Kill(entireProcessTree: false);

        await EngineFixture.UntilAsync(() => !IsRunning(worker));
    }

    [Fact]
    public async Task Many_runs_share_a_few_processes()
    {
        await using var fixture = Start(engine => engine.Options.MaxConcurrentTasks = 3);

        var results = await Task.WhenAll(Enumerable.Range(0, 300).Select(_ => fixture.RunAsync("child.who-am-i", None.Value)));

        Assert.InRange(results.Select(r => r.GetOutput<Identity>().ProcessId).Distinct().Count(), 1, 3);
        Assert.Equal(300, results.Select(r => r.GetOutput<Identity>().RunId).Distinct().Count());
    }

    [Theory]
    [InlineData(nameof(WorkerProcessOptions.MemoryLimit))]
    [InlineData(nameof(WorkerProcessOptions.StartTimeout))]
    [InlineData(nameof(WorkerProcessOptions.HealthCheckInterval))]
    [InlineData(nameof(WorkerProcessOptions.MaxMissedHealthChecks))]
    [InlineData(nameof(WorkerProcessOptions.FileName))]
    [InlineData(nameof(WorkerProcessOptions.MaxTasksPerProcess))]
    public void Bad_settings_stop_the_engine_from_being_created(string setting)
    {
        var error = Assert.Throws<InvalidOperationException>(() => new EngineFixture(engine =>
        {
            var options = engine.Options.WorkerProcesses;
            options.MemoryLimit = setting == nameof(options.MemoryLimit) ? 1 : null;
            options.StartTimeout = TimeSpan.FromSeconds(setting == nameof(options.StartTimeout) ? 0 : 1);
            options.HealthCheckInterval = TimeSpan.FromSeconds(setting == nameof(options.HealthCheckInterval) ? -1 : 1);
            options.MaxMissedHealthChecks = setting == nameof(options.MaxMissedHealthChecks) ? 0 : 1;
            options.FileName = setting == nameof(options.FileName) ? " " : null;
            options.MaxTasksPerProcess = setting == nameof(options.MaxTasksPerProcess) ? 0 : null;
        }));

        Assert.Contains(setting, error.Message);
    }

    [Fact]
    public async Task Ordinary_process_is_not_a_worker()
    {
        Assert.False(WorkerProcess.IsCurrent);
        await using var fixture = new EngineFixture();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await WorkerProcess.RunAsync(new NoServices()));
    }

    private static EngineFixture Start(Action<TaskEngineBuilder>? configure = null, string? workerMode = null)
    {
        var fixture = new EngineFixture(engine =>
        {
            engine.Options.MaxConcurrentTasks = 2;
            engine.Options.WorkerProcesses.FileName = TestWorkerPath;
            if (workerMode is not null)
            {
                engine.Options.WorkerProcesses.Arguments.Add(workerMode);
            }

            engine.AddTasksFrom(typeof(EchoTask).Assembly);
            engine.AddTableTasks().ConfigureTask("table.filter", p => p.Worker = WorkerKind.ChildProcess);
            foreach (var type in typeof(EchoTask).Assembly.GetTypes())
            {
                if (type.GetCustomAttributes(typeof(TaskTypeAttribute), false) is [TaskTypeAttribute { Name: var name }])
                {
                    engine.ConfigureTask(name, p => p.Worker = WorkerKind.ChildProcess);
                }
            }

            configure?.Invoke(engine);
        });
        fixture.Engine.Start();
        return fixture;
    }

    private static Process StartApplication(ProcessStartInfo start)
    {
        start.RedirectStandardOutput = true;
        start.CreateNoWindow = true;
        return Process.Start(start)!;
    }

    private static int[] BlockedProcesses(EngineFixture fixture) =>
    [
        .. fixture.Log.Entries
            .Select(e => Regex.Match(e.Message, @"^Blocking (\d+)$"))
            .Where(m => m.Success)
            .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)),
    ];

    internal static bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private sealed class NoServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}
