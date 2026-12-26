namespace UltimateTaskEngine;

/// <summary>A pipeline described as data. It isn't checked until a <see cref="Pipeline"/> is created from it.</summary>
/// <param name="Name">The pipeline's name.</param>
/// <param name="Steps">The steps, in any order. What each step needs decides when it runs.</param>
/// <param name="Output">The id of the step whose output is the pipeline's output, or null for none.</param>
public sealed record PipelineDefinition(string Name, IReadOnlyList<PipelineStep> Steps, string? Output = null);

/// <summary>One step of a pipeline.</summary>
/// <param name="Id">A name for the step, unique in its pipeline. Case is ignored.</param>
/// <param name="TaskType">The registered name of the task type to run.</param>
/// <param name="Input">Where the input comes from. Null only if the task takes <see cref="None"/>.</param>
/// <param name="After">Ids of steps that must finish first although their output isn't used.</param>
/// <param name="When">A true/false value. The step is skipped if it's false.</param>
/// <param name="Unless">A true/false value. The step is skipped if it's true.</param>
/// <param name="ForEach">
/// A list. If set, the task runs once for each item, and <c>$item</c> in <paramref name="Input"/> is that item.
/// The step's output is the list of the task's outputs, in the items' order.
/// </param>
/// <param name="Parallel">With <paramref name="ForEach"/>, how many items may run at the same time. 1 if not set.</param>
/// <remarks>
/// Skipping a step also skips every step that depends on it, through its output, <paramref name="After"/> or
/// a condition. The other steps carry on, and the pipeline can still succeed. Conditions are checked once for
/// the whole step, before any item runs.
/// </remarks>
public sealed record PipelineStep(
    string Id,
    string TaskType,
    StepInput? Input = null,
    IReadOnlyList<string>? After = null,
    StepInput? When = null,
    StepInput? Unless = null,
    StepInput? ForEach = null,
    int? Parallel = null);
