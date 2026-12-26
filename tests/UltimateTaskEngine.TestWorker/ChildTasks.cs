using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine.TestWorker;

public sealed record Parcel(string Label, (int Width, int Height) Size, IReadOnlyList<double> Weights, DateTimeOffset? Sent);

/// <summary>Returns its input.</summary>
[TaskType("child.echo")]
public sealed class EchoTask : ITask<Parcel?, Parcel?>
{
    public Task<Parcel?> ExecuteAsync(Parcel? input, TaskContext context, CancellationToken cancellationToken) =>
        Task.FromResult(input);
}

public sealed record Identity(int ProcessId, Guid RunId, string TaskType, int Attempt, Guid? ParentRunId, string? StepId, DateTimeOffset RunStartedAt);

/// <summary>Says which process and run it's in.</summary>
[TaskType("child.who-am-i")]
public sealed class WhoAmITask : ITask<None, Identity>
{
    public Task<Identity> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken) => Task.FromResult(
        new Identity(
            Environment.ProcessId, context.RunId, context.TaskType, context.Attempt, context.ParentRunId, context.StepId, context.RunStartedAt));
}

/// <summary>Returns a text of the given length.</summary>
[TaskType("child.long-text")]
public sealed class LongTextTask : ITask<int, string>
{
    public Task<string> ExecuteAsync(int input, TaskContext context, CancellationToken cancellationToken) =>
        Task.FromResult(new string('x', input));
}

/// <summary>Logs in every way there is.</summary>
[TaskType("child.log")]
public sealed class LogTask(ILogger<Parcel> injected) : ITask<None, None>
{
    public Task<None> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken)
    {
        context.Logger.LogWarning(new InvalidDataException("Inner trouble."), "Task {Number} says hello.", 7);
        injected.LogInformation("Injected hello.");
        Console.WriteLine("Console hello.");
        return Task.FromResult(None.Value);
    }
}

/// <summary>Throws.</summary>
[TaskType("child.throw")]
public sealed class ChildThrowTask : ITask<string, None>
{
    public Task<None> ExecuteAsync(string input, TaskContext context, CancellationToken cancellationToken) =>
        throw new IOException(input, new InvalidDataException("The cause."));
}

[TaskType("child.not-ready")]
public sealed class ChildNotReadyTask : ITask<None, None>
{
    public bool CanExecute(TaskContext context) => false;

    public Task<None> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken) =>
        throw new UnreachableException();
}

/// <summary>Ends its whole process on the attempts before the given one.</summary>
[TaskType("child.exit")]
public sealed class ExitTask : ITask<int, int>
{
    public Task<int> ExecuteAsync(int input, TaskContext context, CancellationToken cancellationToken)
    {
        if (context.Attempt < input)
        {
            Console.Error.WriteLine("Last words.");
            Environment.Exit(3);
        }

        return Task.FromResult(Environment.ProcessId);
    }
}

/// <summary>Calls itself forever. No .NET process survives this.</summary>
[TaskType("child.stack-overflow")]
public sealed class StackOverflowTask : ITask<int, int>
{
    public Task<int> ExecuteAsync(int input, TaskContext context, CancellationToken cancellationToken) =>
        Task.FromResult(Deeper(input));

    private static int Deeper(int depth) => depth < 0 ? 0 : Deeper(depth + 1) + 1;
}

/// <summary>Ends its process after a reason and a long stack trace, as a crash does.</summary>
[TaskType("child.long-last-words")]
public sealed class LongLastWordsTask : ITask<None, None>
{
    public Task<None> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken)
    {
        Console.Error.WriteLine("The reason.");
        for (var i = 0; i < 100; i++)
        {
            Console.Error.WriteLine($"   at Frame{i}()");
        }

        Environment.Exit(3);
        return Task.FromResult(None.Value);
    }
}

/// <summary>Takes memory until there is none left. Gives up at 1 GB, in case there's no limit.</summary>
[TaskType("child.memory-eater")]
public sealed class MemoryEaterTask : ITask<None, None>
{
    public Task<None> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken)
    {
        var eaten = new List<byte[]>();
        while (eaten.Count < 1024)
        {
            eaten.Add(new byte[1024 * 1024]);
        }

        throw new InvalidOperationException($"Nothing stopped it from taking {eaten.Count} MB.");
    }
}

/// <summary>Waits until it's cancelled, and behaves.</summary>
[TaskType("child.polite")]
public sealed class PoliteTask : ITask<None, None>
{
    public async Task<None> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return None.Value;
    }
}

/// <summary>Logs its process id, then blocks forever whatever anyone says.</summary>
[TaskType("child.blocker")]
public sealed class ChildBlockerTask : ITask<None, None>
{
    public Task<None> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken)
    {
        context.Logger.LogInformation("Blocking {ProcessId}", Environment.ProcessId);
        Thread.Sleep(Timeout.Infinite);
        return Task.FromResult(None.Value);
    }
}
