namespace UltimateTaskEngine.Tests;

[TaskType("toy.word-count")]
public sealed class WordCountTask : ITask<string, int>
{
    public Task<int> ExecuteAsync(string input, TaskContext context, CancellationToken cancellationToken) =>
        Task.FromResult(input.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
}

[TaskType("toy.throw")]
public sealed class ThrowTask : ITask<string, None>
{
    public Task<None> ExecuteAsync(string input, TaskContext context, CancellationToken cancellationToken) =>
        throw new InvalidDataException(input);
}

[TaskType("toy.out-of-memory")]
public sealed class OutOfMemoryTask : ITask<None, None>
{
    public Task<None> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken) =>
        throw new OutOfMemoryException();
}

[TaskType("toy.not-ready")]
public sealed class NotReadyTask : ITask<None, None>
{
    public bool CanExecute(TaskContext context) => false;

    public Task<None> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Must not be called.");
}

/// <summary>Says when its run started. Fails on the attempts before the given one.</summary>
[TaskType("toy.started-at")]
public sealed class StartedAtTask : ITask<int, DateTimeOffset>
{
    public Task<DateTimeOffset> ExecuteAsync(int input, TaskContext context, CancellationToken cancellationToken) =>
        context.Attempt < input ? throw new IOException("Not yet.") : Task.FromResult(context.RunStartedAt);
}

/// <summary>Cancels itself with a token that isn't the run's.</summary>
[TaskType("toy.foreign-cancel")]
public sealed class ForeignCancelTask : ITask<None, None>
{
    public Task<None> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken) =>
        throw new OperationCanceledException(new CancellationToken(canceled: true));
}

/// <summary>Signals that it started, then waits until the test opens the gate.</summary>
[TaskType("toy.gate")]
public sealed class GateTask(Gate gate) : ITask<None, None>
{
    public async Task<None> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken)
    {
        gate.Started.Release();
        await gate.Open.Task.WaitAsync(cancellationToken);
        return None.Value;
    }
}

/// <summary>Like the gate task, but ignores cancellation.</summary>
[TaskType("toy.stubborn")]
public sealed class StubbornTask(Gate gate) : ITask<None, None>
{
    public async Task<None> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken)
    {
        gate.Started.Release();
        await gate.Open.Task;
        return None.Value;
    }
}

[TaskType("toy.disposable")]
public sealed class DisposableTask(Gate gate) : ITask<bool, None>, IDisposable
{
    private bool _throwOnDispose;

    public Task<None> ExecuteAsync(bool input, TaskContext context, CancellationToken cancellationToken)
    {
        _throwOnDispose = input;
        return Task.FromResult(None.Value);
    }

    public void Dispose()
    {
        gate.Disposals++;
        if (_throwOnDispose)
        {
            throw new InvalidOperationException("Dispose failed.");
        }
    }
}

/// <summary>Lets a test control and observe the toy tasks.</summary>
public sealed class Gate
{
    public SemaphoreSlim Started { get; } = new(0);

    public TaskCompletionSource Open { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Disposals { get; set; }
}
