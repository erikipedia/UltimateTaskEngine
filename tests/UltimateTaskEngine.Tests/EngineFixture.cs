using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine.Tests;

/// <summary>An engine with every toy task registered, plus what's needed to watch it.</summary>
internal sealed class EngineFixture : IAsyncDisposable
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly ServiceProvider _provider;

    public EngineFixture(Action<TaskEngineBuilder>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(Log));
        services.AddSingleton(Gate);
        services.AddSingleton(Crowd);
        services.AddUltimateTaskEngine(engine =>
        {
            engine.AddTasksFrom(new AssemblyOf(
                typeof(WordCountTask),
                typeof(ThrowTask),
                typeof(OutOfMemoryTask),
                typeof(NotReadyTask),
                typeof(StartedAtTask),
                typeof(ForeignCancelTask),
                typeof(GateTask),
                typeof(StubbornTask),
                typeof(DisposableTask),
                typeof(CalculateTask),
                typeof(PickyTask),
                typeof(SumAndClearTask),
                typeof(DescribeRunTask),
                typeof(IsLongTask),
                typeof(FlakyTask),
                typeof(CpuEaterTask),
                typeof(BlockerTask),
                typeof(WrapsCancellationTask),
                typeof(CrowdTask)));
            configure?.Invoke(engine);
        });
        _provider = services.BuildServiceProvider(validateScopes: true);
        Engine = _provider.GetRequiredService<TaskEngine>();
    }

    public TaskEngine Engine { get; }

    public Gate Gate { get; } = new();

    public Crowd Crowd { get; } = new();

    public LogCollector Log { get; } = new();

    public async Task<TaskRunResult> RunAsync(string taskType, object? input) =>
        await Engine.Submit(taskType, input).Completion.WaitAsync(Limit);

    public PipelineRunHandle Submit(PipelineBuilder builder, object? input = null) =>
        Engine.Submit(Engine.CreatePipeline(builder.Build()), input);

    /// <summary>Waits for something to become true, calling <paramref name="nudge"/> between checks.</summary>
    public static async Task UntilAsync(Func<bool> condition, Action? nudge = null)
    {
        var deadline = TimeProvider.System.GetTimestamp();
        while (!condition())
        {
            Assert.True(TimeProvider.System.GetElapsedTime(deadline) < Limit, "Waited too long.");
            nudge?.Invoke();
            await Task.Delay(1);
        }
    }

    public async Task WaitForStartsAsync(int count)
    {
        for (var i = 0; i < count; i++)
        {
            Assert.True(await Gate.Started.WaitAsync(Limit), "A task didn't start in time.");
        }
    }

    public ValueTask DisposeAsync()
    {
        Gate.Open.TrySetResult();
        return _provider.DisposeAsync();
    }
}

internal sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

internal sealed class LogCollector : ILoggerProvider, ILogger
{
    public ConcurrentQueue<LogEntry> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Entries.Enqueue(new LogEntry(logLevel, formatter(state, exception), exception));

    public void Dispose()
    {
    }
}
