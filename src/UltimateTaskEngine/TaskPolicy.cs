using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine;

/// <summary>What the engine does when a run has failed and no attempts are left.</summary>
public enum FailureAction
{
    /// <summary>Only the run fails. If it's a pipeline step, its pipeline fails too.</summary>
    FailRun,

    /// <summary>The run ends as <see cref="TaskRunState.Fatal"/> and the whole engine stops.</summary>
    StopEngine,
}

/// <summary>Where a task type executes.</summary>
public enum WorkerKind
{
    /// <summary>In the engine's own process. Fast, but a task that crashes its process takes the engine with it.</summary>
    InProcess,

    /// <summary>
    /// In a separate process that the engine can kill and replace. The application must call
    /// <see cref="WorkerProcess.RunAsync"/>, and the task's input and output must survive being turned into
    /// JSON and back. On an agent, the agent's own registration can say this too: the engine's says
    /// <see cref="Agent"/>, and each agent decides how it executes what it's given.
    /// </summary>
    ChildProcess,

    /// <summary>
    /// On an agent: another computer, or another program on this one, that has the same task type and is
    /// connected to this engine. The engine needs <see cref="TaskEngineOptions.AgentServer"/>. The input and output
    /// must survive being turned into JSON and back, and they travel through the engine, up to 256 MB each.
    /// </summary>
    /// <remarks>
    /// The time limit includes waiting for an agent with a free slot. If an agent is lost, the run ends as
    /// <see cref="TaskRunState.WorkerLost"/>, which the policy can retry on another agent.
    /// </remarks>
    Agent,
}

/// <summary>The limits and failure handling for one task type.</summary>
/// <remarks>
/// Plain settings, so they can be bound from configuration. They're read once, when the engine is created.
/// </remarks>
public sealed partial class TaskPolicy
{
    // The longest time that .NET timers accept, about 24 days.
    internal static readonly TimeSpan LongestTime = TimeSpan.FromMilliseconds(int.MaxValue);

    private List<string> _agentTags = [];

    /// <summary>Where tasks of this type execute. Defaults to the engine's own process.</summary>
    public WorkerKind Worker { get; set; } = WorkerKind.InProcess;

    /// <summary>With <see cref="WorkerKind.Agent"/>, tags an agent must have to be given this type, such as <c>can-reach-db</c>.</summary>
    public IList<string> AgentTags => _agentTags;

    /// <summary>
    /// How long one attempt may take. Null, the default, means no limit. In a child process, a task that
    /// ignores its cancellation token is killed, and the limit includes starting the process if none is
    /// free. In the engine's process it can't be killed: its run ends as <see cref="TaskRunState.TimedOut"/>
    /// without a retry, but it keeps its worker slot until it returns.
    /// </summary>
    public TimeSpan? Timeout { get; set; }

    /// <summary>How many runs of this type may execute at the same time. Null, the default, means no limit of its own.</summary>
    public int? MaxConcurrent { get; set; }

    /// <summary>How many times to try in total. Defaults to 1, so nothing is retried. Retried tasks must be safe to repeat.</summary>
    public int MaxAttempts { get; set; } = 1;

    /// <summary>How long to wait after the first failed attempt. Defaults to 1 second.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>What to multiply the delay by after each further failure. Defaults to 2.</summary>
    public double RetryBackoff { get; set; } = 2;

    /// <summary>The longest delay between attempts. Defaults to 5 minutes.</summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Says whether an error is worth another attempt. Null, the default, means every error is. For a task
    /// in a child process it's called there, so it sees the original exception. Time limits and lost
    /// workers are always judged in the engine, as <see cref="TimeoutException"/> and
    /// <see cref="WorkerLostException"/>.
    /// </summary>
    public Func<Exception, bool>? RetryWhen { get; set; }

    /// <summary>What to do when no attempts are left. Defaults to failing only the run.</summary>
    public FailureAction OnFailure { get; set; } = FailureAction.FailRun;

    internal bool IsWorthRetrying(Exception error, Guid runId, string taskType, ILogger logger)
    {
        try
        {
            return RetryWhen?.Invoke(error) ?? true;
        }
        catch (Exception exception)
        {
            LogRetryWhenFailed(logger, taskType, runId, exception);
            return false;
        }
    }

    internal TaskPolicy Copy()
    {
        var copy = (TaskPolicy)MemberwiseClone();

        // Each copy gets its own list, or changing one type's tags would change every type's.
        copy._agentTags = [.. _agentTags];
        return copy;
    }

    internal TimeSpan DelayAfter(int failedAttempts)
    {
        var milliseconds = RetryDelay.TotalMilliseconds * Math.Pow(RetryBackoff, failedAttempts - 1);
        return milliseconds < MaxRetryDelay.TotalMilliseconds ? TimeSpan.FromMilliseconds(milliseconds) : MaxRetryDelay;
    }

    internal void Validate(string taskType)
    {
        Check(Enum.IsDefined(Worker), nameof(Worker), Worker);
        Check(Timeout is null || (Timeout > TimeSpan.Zero && Timeout <= LongestTime), nameof(Timeout), Timeout);
        Check(MaxConcurrent is null or >= 1, nameof(MaxConcurrent), MaxConcurrent);
        Check(MaxAttempts >= 1, nameof(MaxAttempts), MaxAttempts);
        Check(RetryDelay >= TimeSpan.Zero && RetryDelay <= LongestTime, nameof(RetryDelay), RetryDelay);
        Check(RetryBackoff >= 1 && double.IsFinite(RetryBackoff), nameof(RetryBackoff), RetryBackoff);
        Check(MaxRetryDelay >= TimeSpan.Zero && MaxRetryDelay <= LongestTime, nameof(MaxRetryDelay), MaxRetryDelay);
        Check(Enum.IsDefined(OnFailure), nameof(OnFailure), OnFailure);

        void Check(bool valid, string setting, object? value)
        {
            if (!valid)
            {
                throw new InvalidOperationException($"The policy for task type '{taskType}' is not valid: {setting} can't be {value}.");
            }
        }
    }

    [LoggerMessage(EventId = 22, Level = LogLevel.Error, Message = "RetryWhen for task type {TaskType} threw, so run {RunId} isn't retried.")]
    private static partial void LogRetryWhenFailed(ILogger logger, string taskType, Guid runId, Exception exception);
}
