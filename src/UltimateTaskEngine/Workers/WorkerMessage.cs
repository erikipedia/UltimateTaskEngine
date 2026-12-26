using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine;

/// <summary>A message between the engine and a worker in another process, or between a server and an agent.</summary>
/// <remarks>
/// The names below are what's sent, so the classes can be renamed freely. Lease ids are only used with agents:
/// every assignment gets one, so a late message about an assignment that was given up on is recognized.
/// </remarks>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(WorkerReady), "ready")]
[JsonDerivedType(typeof(RunTask), "run")]
[JsonDerivedType(typeof(TaskStarted), "started")]
[JsonDerivedType(typeof(TaskEnded), "ended")]
[JsonDerivedType(typeof(CancelTask), "cancel")]
[JsonDerivedType(typeof(WorkerLog), "log")]
[JsonDerivedType(typeof(Ping), "ping")]
[JsonDerivedType(typeof(Pong), "pong")]
[JsonDerivedType(typeof(Shutdown), "shutdown")]
[JsonDerivedType(typeof(AgentHello), "agent-hello")]
[JsonDerivedType(typeof(AgentWelcome), "agent-welcome")]
[JsonDerivedType(typeof(AgentRejected), "agent-rejected")]
[JsonDerivedType(typeof(AgentDrain), "agent-drain")]
internal abstract record WorkerMessage;

/// <summary>Worker to engine, once, before anything else.</summary>
internal sealed record WorkerReady(int ProtocolVersion, IReadOnlyList<TaskSignature> TaskTypes) : WorkerMessage
{
    public const int CurrentVersion = 2;
}

/// <summary>Engine to worker: execute this. A worker executes one task at a time.</summary>
internal sealed record RunTask(RunInfo Run, JsonElement Input, Guid? LeaseId = null) : WorkerMessage;

/// <summary>Worker to engine: the task agreed to run and is about to be called.</summary>
/// <remarks>An agent adds whether it can kill the task, which it can if the task has a process of its own.</remarks>
internal sealed record TaskStarted(Guid RunId, Guid? LeaseId = null, bool CanKill = false) : WorkerMessage;

/// <summary>Worker to engine: the attempt is over and the worker is free.</summary>
internal sealed record TaskEnded(
    Guid RunId, TaskRunState State, JsonElement? Output = null, TaskError? Error = null, Guid? LeaseId = null) : WorkerMessage;

/// <summary>Engine to worker: cancel the task's token.</summary>
internal sealed record CancelTask(Guid RunId, Guid? LeaseId = null) : WorkerMessage;

/// <summary>Worker to engine: something was logged in the worker.</summary>
internal sealed record WorkerLog(LogLevel Level, string Category, string Message) : WorkerMessage;

/// <summary>Engine to worker: are you still there?</summary>
internal sealed record Ping : WorkerMessage;

/// <summary>Worker to engine: yes.</summary>
/// <remarks>Agents add how busy their computer is; child processes don't.</remarks>
internal sealed record Pong(double? CpuBusy = null, long? FreeMemoryBytes = null, int? Running = null) : WorkerMessage;

/// <summary>Engine to worker: end, there is no more work.</summary>
internal sealed record Shutdown : WorkerMessage;

/// <summary>Agent to server, once, right after connecting: who it is, what it can run, and how much at once.</summary>
internal sealed record AgentHello(
    int ProtocolVersion,
    string AgentId,
    string Key,
    string Machine,
    int Slots,
    IReadOnlyList<string> Tags,
    IReadOnlyList<TaskSignature> TaskTypes,
    AgentCapabilities? Capabilities = null) : WorkerMessage
{
    public const int CurrentVersion = 2;
}

/// <summary>Server to agent: accepted. Work follows, at most as much at once as the agent has slots.</summary>
/// <remarks>The grace period is how long the server waits for a cancelled task to end, so the agent can kill it in time.</remarks>
internal sealed record AgentWelcome(string Server, TimeSpan HeartbeatInterval, TimeSpan? GracePeriod = null) : WorkerMessage;

/// <summary>Server to agent: not accepted, and why. The server closes the connection.</summary>
internal sealed record AgentRejected(string Reason) : WorkerMessage;

/// <summary>Agent to server: send no more work. What it's running carries on.</summary>
internal sealed record AgentDrain : WorkerMessage;

/// <summary>An exception, reduced to what can be sent safely.</summary>
/// <param name="Type">The exception's type name.</param>
/// <param name="Message">Its message.</param>
/// <param name="Details">Everything, including the stack trace and inner exceptions.</param>
/// <param name="WorthRetrying">What the policy's <see cref="TaskPolicy.RetryWhen"/> said about the original exception.</param>
internal sealed record TaskError(string Type, string Message, string Details, bool WorthRetrying);

/// <summary>What the engine and a worker have to agree on about a task type.</summary>
internal sealed record TaskSignature(string Name, string Input, string Output, bool HasRetryWhen)
{
    public static TaskSignature Of(TaskDescriptor descriptor) => new(
        descriptor.Name, descriptor.InputType.ToString(), descriptor.OutputType.ToString(), descriptor.Policy.RetryWhen is not null);
}
