namespace UltimateTaskEngine;

/// <summary>Writes a <see cref="PipelineDefinition"/> in C#.</summary>
/// <param name="name">The pipeline's name.</param>
public sealed class PipelineBuilder(string name)
{
    private readonly List<PipelineStep> _steps = [];
    private string? _output;

    /// <summary>Adds a step.</summary>
    /// <param name="id">A name for the step, unique in this pipeline.</param>
    /// <param name="taskType">The registered name of the task type to run.</param>
    /// <param name="input">Where the input comes from. Leave out only if the task takes <see cref="None"/>.</param>
    /// <param name="after">Ids of steps that must finish first although their output isn't used.</param>
    /// <returns>This builder.</returns>
    public PipelineBuilder Step(string id, string taskType, StepInput? input = null, params string[] after)
    {
        _steps.Add(new PipelineStep(id, taskType, input, [.. after]));
        return this;
    }

    /// <summary>Skips the step added last, and every step that depends on it, if a value is false.</summary>
    /// <param name="condition">Where the true/false value comes from.</param>
    /// <returns>This builder.</returns>
    public PipelineBuilder When(StepInput condition) => ChangeLast(step => step.When is null
        ? step with { When = condition }
        : throw new InvalidOperationException($"Step '{step.Id}' already has a 'when' condition."));

    /// <summary>Skips the step added last, and every step that depends on it, if a value is true.</summary>
    /// <param name="condition">Where the true/false value comes from.</param>
    /// <returns>This builder.</returns>
    public PipelineBuilder Unless(StepInput condition) => ChangeLast(step => step.Unless is null
        ? step with { Unless = condition }
        : throw new InvalidOperationException($"Step '{step.Id}' already has an 'unless' condition."));

    /// <summary>
    /// Runs the step added last once for each item of a list. Its input can use <see cref="StepInput.Item"/>, and
    /// its output becomes the list of the task's outputs, in the items' order. If an item fails, the items that
    /// haven't ended are cancelled and the step fails.
    /// </summary>
    /// <param name="items">Where the list comes from.</param>
    /// <param name="parallel">How many items may run at the same time.</param>
    /// <returns>This builder.</returns>
    public PipelineBuilder ForEach(StepInput items, int parallel = 1) => ChangeLast(step => step.ForEach is null
        ? step with { ForEach = items ?? throw new ArgumentNullException(nameof(items)), Parallel = parallel }
        : throw new InvalidOperationException($"Step '{step.Id}' already has a list."));

    /// <summary>Makes a step's output the pipeline's output.</summary>
    /// <param name="stepId">The step's id.</param>
    /// <returns>This builder.</returns>
    public PipelineBuilder Returns(string stepId)
    {
        _output = stepId;
        return this;
    }

    /// <summary>Creates the definition.</summary>
    /// <returns>The definition.</returns>
    public PipelineDefinition Build() => new(name, [.. _steps], _output);

    private PipelineBuilder ChangeLast(Func<PipelineStep, PipelineStep> change)
    {
        if (_steps.Count == 0)
        {
            throw new InvalidOperationException("Add the step first.");
        }

        _steps[^1] = change(_steps[^1]);
        return this;
    }
}
