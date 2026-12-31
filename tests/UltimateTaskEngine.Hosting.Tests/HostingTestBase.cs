using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace UltimateTaskEngine.Hosting.Tests;

/// <summary>Starts applications with jobs, on a clock that the test moves.</summary>
public abstract class HostingTestBase : IDisposable
{
    protected static DateTimeOffset Start { get; } = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    protected string TestFolder { get; } = Directory.CreateTempSubdirectory("ute-host-").FullName;

    protected FakeTimeProvider Time { get; } = new(Start);

    protected JobLog Log { get; } = new();

    protected string Database { get => field ?? Path.Combine(TestFolder, "history.db"); set; }

    protected static PipelineDefinition Recording => new PipelineBuilder("record")
        .Step("record", "job.record", StepInput.Pipeline)
        .Returns("record")
        .Build();

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(TestFolder, recursive: true);
    }

    protected static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => KeyValuePair.Create<string, string?>(v.Key, v.Value))).Build();

    /// <summary>A pipeline whose only step takes one named value of the job's data.</summary>
    protected static Action<TaskEngineHostBuilder> LeaveInPlace(string folder, string? failed = null) => h => h.AddJob("files", Recording)
        .OnFileArrival(folder, "*.csv", o => (o.PollInterval, o.QuietFor, o.FailedFolder) = (TimeSpan.FromSeconds(1), TimeSpan.Zero, failed));

    protected static PipelineDefinition Data(string name, string task) =>
        new PipelineBuilder("data").Step("it", task, StepInput.From($"$input.data.{name}")).Returns("it").Build();

    protected static IRunHistory History(RunningHost host) => host.Provider.GetRequiredService<IRunHistory>();

    protected static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    protected static async Task Eventually(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "It didn't happen in time.");
            await Task.Delay(20);
        }
    }

    /// <summary>Waits until no job is running and every schedule has its next time worked out.</summary>
    protected Task Settle(RunningHost host) => Eventually(() => Task.FromResult(host.Host.Runners.All(r =>
        !r.IsRunning && (r.Job.Schedule is null || r.NextRunAt > Time.GetUtcNow().UtcDateTime))));

    protected string Folder(string name) => Directory.CreateDirectory(Path.Combine(TestFolder, name)).FullName;

    /// <summary>Moves the clock on in steps until the condition holds, giving the host time to react to each.</summary>
    protected async Task AdvanceUntil(Func<bool> condition, TimeSpan step)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "It didn't happen in time.");
            Time.Advance(step);
            for (var i = 0; i < 25 && !condition(); i++)
            {
                await Task.Delay(20);
            }
        }
    }

    protected ServiceCollection Services(Action<TaskEngineHostBuilder> configure, Action<TaskEngineBuilder>? engine = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(Time);
        services.AddSingleton(Log);
        services.AddSingleton<IHostApplicationLifetime, Lifetime>();
        services.AddUltimateTaskEngine(e =>
        {
            e.AddTask<RecordJobTask>().AddTask<StopEngineTask>().AddTask<DoubleTask>().AddTask<TextTask>().AddTask<OrderTask>();
            engine?.Invoke(e);
        });
        services.AddTaskEngineHost(h =>
        {
            h.UseSqliteHistory(Database);
            configure(h);
        });
        return services;
    }

    protected async Task<RunningHost> StartAsync(
        Action<TaskEngineHostBuilder> configure, Action<TaskEngineBuilder>? engine = null, bool settle = true)
    {
        var provider = Services(configure, engine).BuildServiceProvider();
        var host = provider.GetRequiredService<TaskEngineHost>();
        try
        {
            await host.StartAsync(default);
        }
        catch
        {
            await provider.DisposeAsync();
            throw;
        }

        // The clock mustn't move until every schedule has worked out its first time.
        var running = new RunningHost(provider, host);
        if (settle)
        {
            await Settle(running);
        }

        return running;
    }

    protected internal sealed class RunningHost(ServiceProvider provider, TaskEngineHost host) : IAsyncDisposable
    {
        public ServiceProvider Provider => provider;

        public TaskEngineHost Host => host;

        public async ValueTask DisposeAsync()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await host.StopAsync(limit.Token);
            await provider.DisposeAsync();
        }
    }

    protected sealed class Lifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => _stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => _stopping.Cancel();

        public void Dispose() => _stopping.Dispose();
    }

    /// <summary>Makes a job without a host, to check its settings.</summary>
    protected sealed class TaskEngineHostBuilderProbe
    {
        public JobDefinition Job { get; }

        public TaskEngineHostBuilderProbe()
        {
            JobDefinition? job = null;
            new ServiceCollection().AddTaskEngineHost(h =>
            {
                h.UseHistory(_ => null!);
                job = h.AddJob("probe", Recording);
            });
            Job = job!;
        }
    }

    /// <summary>Gives the transitions a run has had so far, for a history that wasn't attached to the engine.</summary>
    protected static class RecordingObserver
    {
        public static IEnumerable<(TaskRun, TaskRunTransition)> Replay(PipelineRunHandle handle) =>
            new[] { handle.Run }.Concat(handle.Steps.Values).SelectMany(r => r.History.Select(t => (r, t)));
    }
}
