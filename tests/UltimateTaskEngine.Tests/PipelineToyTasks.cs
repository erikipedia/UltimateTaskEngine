namespace UltimateTaskEngine.Tests;

public enum Operation
{
    Add,
    Multiply,
}

/// <summary>Several inputs and a setting with a default, as a step that joins two branches would have.</summary>
public sealed record CalculateInput(int Left, int Right, Operation Operation = Operation.Add);

[TaskType("toy.calculate")]
public sealed class CalculateTask : ITask<CalculateInput, int>
{
    public Task<int> ExecuteAsync(CalculateInput input, TaskContext context, CancellationToken cancellationToken) =>
        Task.FromResult(input.Operation == Operation.Add ? input.Left + input.Right : input.Left * input.Right);
}

public sealed record PickyInput
{
    public PickyInput(int number) =>
        Number = number >= 0 ? number : throw new ArgumentOutOfRangeException(nameof(number));

    public int Number { get; }
}

[TaskType("toy.picky")]
public sealed class PickyTask : ITask<PickyInput, int>
{
    public Task<int> ExecuteAsync(PickyInput input, TaskContext context, CancellationToken cancellationToken) =>
        Task.FromResult(input.Number);
}

/// <summary>Changes the array it's given, which a careful engine must not let other runs see.</summary>
[TaskType("toy.sum-and-clear")]
public sealed class SumAndClearTask : ITask<int[], int>
{
    public Task<int> ExecuteAsync(int[] input, TaskContext context, CancellationToken cancellationToken)
    {
        var sum = input.Sum();
        Array.Clear(input);
        return Task.FromResult(sum);
    }
}

[TaskType("toy.is-long")]
public sealed class IsLongTask : ITask<string, bool>
{
    public Task<bool> ExecuteAsync(string input, TaskContext context, CancellationToken cancellationToken) =>
        Task.FromResult(input.Length > 10);
}

[TaskType("toy.describe-run")]
public sealed class DescribeRunTask : ITask<None, string>
{
    public Task<string> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken) =>
        Task.FromResult($"{context.StepId} {context.ParentRunId}");
}
