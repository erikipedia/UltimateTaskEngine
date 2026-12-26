namespace UltimateTaskEngine;

/// <summary>One change of state in a run's history.</summary>
/// <param name="From">The state before.</param>
/// <param name="To">The state after.</param>
/// <param name="At">When it happened.</param>
/// <param name="Reason">Why, if there's more to say than the states themselves.</param>
public sealed record TaskRunTransition(TaskRunState From, TaskRunState To, DateTimeOffset At, string? Reason);
