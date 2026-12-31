namespace UltimateTaskEngine.Tests;

/// <summary>Fails until the attempt given as input, then returns that attempt's number.</summary>
[TaskType("bad.flaky")]
public sealed class FlakyTask : ITask<int, int>
{
    public Task<int> ExecuteAsync(int input, TaskContext context, CancellationToken cancellationToken) =>
        context.Attempt >= input
            ? Task.FromResult(context.Attempt)
            : throw new IOException($"Attempt {context.Attempt} failed.");
}

/// <summary>Burns CPU without ever awaiting, but checks for cancellation.</summary>
[TaskType("bad.cpu-eater")]
public sealed class CpuEaterTask : ITask<None, None>
{
    // Only cancelling ends it.
    // ReSharper disable once FunctionNeverReturns
    public Task<None> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}

/// <summary>Blocks its thread and ignores cancellation, until the test lets it go.</summary>
[TaskType("bad.blocker")]
public sealed class BlockerTask(Gate gate) : ITask<None, None>
{
    public Task<None> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken)
    {
        gate.Started.Release();
        gate.Open.Task.Wait(CancellationToken.None);
        return Task.FromResult(None.Value);
    }
}

/// <summary>Turns cancellation into an error of its own, as some libraries do.</summary>
[TaskType("bad.wraps-cancellation")]
public sealed class WrapsCancellationTask : ITask<None, None>
{
    public async Task<None> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        catch (OperationCanceledException exception)
        {
            throw new InvalidDataException("Connection lost.", exception);
        }

        return None.Value;
    }
}

/// <summary>Records how many copies of itself run at once.</summary>
[TaskType("toy.crowd")]
public sealed class CrowdTask(Crowd crowd) : ITask<None, None>
{
    public async Task<None> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken)
    {
        crowd.Enter();
        try
        {
            await Task.Yield();
            return None.Value;
        }
        finally
        {
            crowd.Leave();
        }
    }
}

public sealed class Crowd
{
    private readonly Lock _gate = new();
    private int _now;

    public int Most { get; private set; }

    public void Enter()
    {
        lock (_gate)
        {
            Most = Math.Max(Most, ++_now);
        }
    }

    public void Leave()
    {
        lock (_gate)
        {
            _now--;
        }
    }
}
