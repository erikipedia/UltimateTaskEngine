namespace UltimateTaskEngine;

/// <summary>Engine settings. Read once, when the engine is created.</summary>
public sealed class TaskEngineOptions
{
    /// <summary>How many tasks may run at the same time. Defaults to the number of processors.</summary>
    public int MaxConcurrentTasks { get; set; } = Environment.ProcessorCount;

    /// <summary>
    /// How long a task gets to return after its time limit, or after a stopping engine cancels it, before
    /// the engine gives up on it, or kills it if it's in a child process. Defaults to 5 seconds.
    /// </summary>
    public TimeSpan CancellationGracePeriod { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The most items a step with <c>forEach</c> may have. A longer list fails the step before any item runs, so
    /// a mistake can't start runs without end. Defaults to 10,000.
    /// </summary>
    public int MaxForEachItems { get; set; } = 10_000;

    /// <summary>The policy for task types that don't change it.</summary>
    public TaskPolicy DefaultPolicy { get; } = new();

    /// <summary>
    /// Lets agents connect and run the task types whose policy is <see cref="WorkerKind.Agent"/>. Off if not set.
    /// </summary>
    public AgentServerOptions? AgentServer { get; set; }

    /// <summary>Settings for the processes that execute tasks whose policy is <see cref="WorkerKind.ChildProcess"/>.</summary>
    public WorkerProcessOptions WorkerProcesses { get; } = new();

    internal void Validate()
    {
        if (MaxConcurrentTasks < 1)
        {
            throw new InvalidOperationException($"{nameof(MaxConcurrentTasks)} must be at least 1, but is {MaxConcurrentTasks}.");
        }

        if (MaxForEachItems < 1)
        {
            throw new InvalidOperationException($"{nameof(MaxForEachItems)} must be at least 1, but is {MaxForEachItems}.");
        }

        WorkerProcesses.Validate();
        if (CancellationGracePeriod < TimeSpan.Zero || CancellationGracePeriod > TaskPolicy.LongestTime)
        {
            throw new InvalidOperationException(
                $"{nameof(CancellationGracePeriod)} must be between 0 and {TaskPolicy.LongestTime}, but is {CancellationGracePeriod}.");
        }
    }
}
