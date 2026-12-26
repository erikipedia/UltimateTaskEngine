using System.Collections.Frozen;

namespace UltimateTaskEngine;

/// <summary>Lets the caller who submitted a pipeline follow it, wait for it or cancel it.</summary>
public sealed class PipelineRunHandle
{
    private readonly Action _cancel;

    internal PipelineRunHandle(PipelineRunEntry entry, Action cancel)
    {
        Run = entry.Run;
        Completion = entry.Completion;
        Steps = entry.Steps.ToFrozenDictionary(s => s.Run.StepId!, s => s.Run, StringComparer.OrdinalIgnoreCase);
        _cancel = cancel;
    }

    /// <summary>The live record of the pipeline's own run.</summary>
    public TaskRun Run { get; }

    /// <summary>The live record of every step's run, by step id, including steps that haven't started.</summary>
    public IReadOnlyDictionary<string, TaskRun> Steps { get; }

    /// <summary>
    /// Completes when every step has ended or been skipped. It never faults; check the result. If a step
    /// failed, the result's error is a <see cref="PipelineStepException"/>.
    /// </summary>
    public Task<TaskRunResult> Completion { get; }

    /// <summary>Cancels every step that hasn't ended. Does nothing if the pipeline is already over.</summary>
    public void Cancel() => _cancel();
}
