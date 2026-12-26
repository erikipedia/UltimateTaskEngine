using System.Reflection;

namespace UltimateTaskEngine.Tests;

/// <summary>Deliberately wrong task classes, to prove that registration rejects them.</summary>
internal static class BadTasks
{
    [TaskType("TOY.WORD-COUNT")]
    public sealed class SameName : NoName;

    public class NoName : ITask<None, None>
    {
        public Task<None> ExecuteAsync(None input, TaskContext context, CancellationToken cancellationToken) =>
            Task.FromResult(input);
    }

    [TaskType("bad.not-a-task")]
    public sealed class NotATask;

    [TaskType("bad.two-contracts")]
    public sealed class TwoContracts : NoName, ITask<string, string>
    {
        public Task<string> ExecuteAsync(string input, TaskContext context, CancellationToken cancellationToken) =>
            Task.FromResult(input);
    }
}

/// <summary>Stands in for an assembly that contains only the given types.</summary>
internal sealed class AssemblyOf(params Type[] types) : Assembly
{
    public override Type[] GetTypes() => types;
}
