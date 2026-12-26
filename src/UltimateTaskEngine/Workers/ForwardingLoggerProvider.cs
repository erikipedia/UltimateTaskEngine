using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine;

/// <summary>Sends everything that's logged in a worker process to the engine, so its log has the whole story.</summary>
internal sealed class ForwardingLoggerProvider(MessageConnection connection) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new ForwardingLogger(connection, categoryName);

    public void Dispose()
    {
    }

    private sealed class ForwardingLogger(MessageConnection connection, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (exception is not null)
            {
                message += Environment.NewLine + exception;
            }

            try
            {
                // Waits, so entries keep their order and arrive before the task's result.
                connection.SendAsync(new WorkerLog(logLevel, category, message)).GetAwaiter().GetResult();
            }
            catch (Exception failure) when (failure is IOException or InvalidOperationException or InvalidDataException)
            {
                // The engine is gone, or the entry is absurdly large. Logging must not fail a task.
            }
        }
    }
}
