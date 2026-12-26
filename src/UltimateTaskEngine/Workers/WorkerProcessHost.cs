using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine;

/// <summary>The worker's side of the conversation: executes what the engine sends.</summary>
internal sealed class WorkerProcessHost(
    TaskRegistry registry, IServiceScopeFactory scopes, ILoggerFactory loggers, WorkerProcessOptions options)
{
    private const int EngineGoneExitCode = 70;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);

    private (Guid RunId, CancellationTokenSource Cancellation)? _current;
    private bool _shutdown;

    public async Task RunAsync(string pipeName)
    {
        // Ctrl+C in a console can reach the engine and its workers alike. The engine decides when workers end.
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, signal => signal.Cancel = true);

        var pipe = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var connection = new MessageConnection(pipe);
        await using (connection.ConfigureAwait(false))
        {
            await pipe.ConnectAsync(ConnectTimeout, CancellationToken.None).ConfigureAwait(false);
            await connection.SendAsync(
                    new WorkerReady(WorkerReady.CurrentVersion, [.. registry.Descriptors.Select(TaskSignature.Of)]))
                .ConfigureAwait(false);
            loggers.AddProvider(new ForwardingLoggerProvider(connection));

            var router = new MessageRouter()
                .On<RunTask>(message => Start(connection, message))
                .On<CancelTask>(Cancel)
                .On<Ping>(_ => SendAndForget(connection, new Pong()))
                .On<Shutdown>(_ => _shutdown = true);
            try
            {
                while (!_shutdown && await connection.ReadAsync().ConfigureAwait(false) is { } message)
                {
                    router.Handle(message);
                }
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException)
            {
                // Without a usable connection, the engine is as good as gone.
            }

            if (!_shutdown)
            {
                // Not a normal return: a task may be running that ignores every request to stop.
                Environment.Exit(EngineGoneExitCode);
            }
        }
    }

    // A failure to send means the connection broke. The reading side notices that too and ends the process.
    private static void SendAndForget(MessageConnection connection, WorkerMessage message) =>
        _ = connection.SendAsync(message);

    private void Start(MessageConnection connection, RunTask message)
    {
        var cancellation = new CancellationTokenSource();
        _current = (message.Run.RunId, cancellation);
        _ = Task.Run(async () =>
        {
            try
            {
                var ended = await ExecuteAsync(connection, message, cancellation.Token).ConfigureAwait(false);
                await connection.SendAsync(ended).ConfigureAwait(false);
            }
            catch (InvalidDataException exception)
            {
                // The output was too large to send.
                var failed = new TaskEnded(message.Run.RunId, TaskRunState.Failed, Error: Describe(message.Run, exception));
                await connection.SendAsync(failed).ConfigureAwait(false);
            }
        });
    }

    private void Cancel(CancelTask message)
    {
        // The task may have ended while this was on its way.
        if (_current is { } current && current.RunId == message.RunId)
        {
            _ = current.Cancellation.CancelAsync();
        }
    }

    private async Task<TaskEnded> ExecuteAsync(MessageConnection connection, RunTask message, CancellationToken cancellationToken)
    {
        var run = message.Run;
        try
        {
            var descriptor = registry.Get(run.TaskType);
            var logger = loggers.CreateLogger(descriptor.ImplementationType);
            using var logScope = logger.BeginScope(run.LogProperties());
            var (executed, output) = await TaskInvoker.InvokeAsync(
                scopes,
                descriptor,
                new TaskContext(run, logger),
                () => message.Input.Deserialize(descriptor.InputType, options.Json),
                () => connection.SendAsync(new TaskStarted(run.RunId)),
                cancellationToken).ConfigureAwait(false);
            return executed
                ? new TaskEnded(
                    run.RunId,
                    TaskRunState.Succeeded,
                    JsonSerializer.SerializeToElement(output, descriptor.OutputType, options.Json))
                : new TaskEnded(run.RunId, TaskRunState.CannotExecute);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new TaskEnded(run.RunId, TaskRunState.Cancelled);
        }
        catch (Exception exception)
        {
            return new TaskEnded(
                run.RunId,
                exception is OutOfMemoryException ? TaskRunState.OutOfMemory : TaskRunState.Failed,
                Error: Describe(run, exception));
        }
    }

    private TaskError Describe(RunInfo run, Exception exception) => new(
        exception.GetType().ToString(),
        exception.Message,
        exception.ToString(),
        !registry.TryGet(run.TaskType, out var descriptor)
            || descriptor.Policy.IsWorthRetrying(exception, run.RunId, run.TaskType, loggers.CreateLogger<WorkerProcessHost>()));
}
