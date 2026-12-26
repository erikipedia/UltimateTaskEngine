using System.IO.Pipes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using UltimateTaskEngine;
using UltimateTaskEngine.Tasks;
using UltimateTaskEngine.TestWorker;

// The first argument picks how to behave. None means: like a proper worker.
var mode = args.FirstOrDefault() ?? "worker";
switch (mode)
{
    case "silent":
        // Never connects.
        await Task.Delay(Timeout.Infinite);
        break;

    case "garbage":
        await using (var pipe = await ConnectAsync())
        {
            await pipe.WriteAsync("This is not a message."u8.ToArray());
            await Task.Delay(Timeout.Infinite);
        }

        break;

    case "mute":
        // Says it's ready, then never answers anything. This is how a frozen process looks.
        await using (var pipe = await ConnectAsync())
        {
            await using var connection = new MessageConnection(pipe);
            await using var services = CreateServices(_ => { });
            await connection.SendAsync(new WorkerReady(
                WorkerReady.CurrentVersion,
                [.. services.GetRequiredService<TaskRegistry>().Descriptors.Select(TaskSignature.Of)]));
            await Task.Delay(Timeout.Infinite);
        }

        break;

    case "empty":
        await using (var services = new ServiceCollection().AddLogging().AddUltimateTaskEngine(_ => { }).BuildServiceProvider())
        {
            await WorkerProcess.RunAsync(services);
        }

        break;

    case "forgetful":
        // An application that doesn't check whether it's a worker.
        await using (var services = CreateServices(_ => { }))
        {
            services.GetRequiredService<TaskEngine>().Start();
            await Task.Delay(Timeout.Infinite);
        }

        break;

    case "worker":
        await using (var services = CreateServices(_ => { }))
        {
            await WorkerProcess.RunAsync(services);
        }

        break;

    default:
        // An application with an engine whose workers are the application itself.
        await using (var services = CreateServices(engine =>
        {
            engine.Options.DefaultPolicy.Worker = WorkerKind.ChildProcess;
            engine.Options.WorkerProcesses.Arguments.Add(mode);
        }))
        {
            if (WorkerProcess.IsCurrent)
            {
                await WorkerProcess.RunAsync(services);
                return;
            }

            var engine = services.GetRequiredService<TaskEngine>();
            engine.Start();
            var result = await engine.Submit(mode, None.Value).Completion;
            Console.WriteLine($"{Environment.ProcessId} {result.GetOutput<Identity>().ProcessId}");
            await engine.StopAsync();
        }

        break;
}

static ServiceProvider CreateServices(Action<TaskEngineBuilder> configure) => new ServiceCollection()
    .AddLogging(logging => logging.SetMinimumLevel(LogLevel.Information).AddProvider(new ConsoleLog()))
    .AddUltimateTaskEngine(engine =>
    {
        engine.AddTasksFrom(typeof(EchoTask).Assembly).AddTableTasks();
        configure(engine);
    })
    .BuildServiceProvider();

static async Task<NamedPipeClientStream> ConnectAsync()
{
    var pipe = new NamedPipeClientStream(
        ".",
        Environment.GetEnvironmentVariable(WorkerProcess.PipeVariable)!,
        PipeDirection.InOut,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    await pipe.ConnectAsync();
    return pipe;
}

/// <summary>Writes messages to the console as they are.</summary>
internal sealed class ConsoleLog : ILoggerProvider, ILogger
{
    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Console.WriteLine(formatter(state, exception));

    public void Dispose()
    {
    }
}
