namespace UltimateTaskEngine;

/// <summary>One run of a pipeline: starts each step when its inputs are ready, and ends when every step has.</summary>
internal sealed class PipelineRunEntry : RunEntry
{
    private readonly Lock _gate = new();
    private readonly Pipeline _pipeline;
    private readonly RunTracker _tracker;
    private readonly Action<TaskRunEntry> _enqueue;
    private readonly int _maxItems;
    private readonly PipelineValues _values;
    private readonly TaskRunEntry[] _steps;
    private readonly int[] _waitingFor;
    private readonly string?[] _skipReasons;
    private readonly Queue<int> _ready = new();
    private bool _starting;
    private int _unfinished;
    private bool _ending;
    private bool _allDone = true;
    private PipelineStepException? _failure;

    public PipelineRunEntry(
        Pipeline pipeline, object? input, RunTracker tracker, Action<TaskRunEntry> enqueue, int maxItems, Guid? id = null)
        : base(tracker.CreateRun(pipeline.Name, id: id))
    {
        _pipeline = pipeline;
        _tracker = tracker;
        _enqueue = enqueue;
        _maxItems = maxItems;
        _unfinished = pipeline.Nodes.Count;
        _values = new PipelineValues(input, pipeline.Nodes.Count);
        _waitingFor = [.. pipeline.Nodes.Select(n => n.DependencyCount)];
        _skipReasons = new string?[pipeline.Nodes.Count];

        // Every step gets its record now, so a step that never starts is still visible, and says why.
        _steps =
        [
            .. pipeline.Nodes.Select((node, i) => new TaskRunEntry(
                tracker.CreateRun(node.Task.Name, Run, node.Id),
                node.Task,
                () => node.GetInput(_values),
                result => OnStepEnded(i, result))),
        ];
    }

    public IReadOnlyList<TaskRunEntry> Steps => _steps;

    public void Start()
    {
        BeginWaiting();
        lock (_gate)
        {
            for (var i = 0; i < _steps.Length; i++)
            {
                if (_pipeline.Nodes[i].DependencyCount == 0)
                {
                    _ready.Enqueue(i);
                }
            }
        }

        StartReadySteps();
    }

    /// <summary>Starts no more steps, and cancels the ones that haven't ended.</summary>
    public void CancelSteps(string reason)
    {
        lock (_gate)
        {
            _ending = true;
        }

        foreach (var step in _steps)
        {
            _tracker.Cancel(step, reason);
        }
    }

    private void OnStepEnded(int index, TaskRunResult result)
    {
        string? abortReason = null;
        bool finished;
        lock (_gate)
        {
            _unfinished--;
            finished = _unfinished == 0;
            if (result.State is TaskRunState.Succeeded or TaskRunState.Skipped)
            {
                _values.Outputs[index] = result.Output;
                foreach (var dependent in _pipeline.Nodes[index].Dependents)
                {
                    if (result.State == TaskRunState.Skipped)
                    {
                        _skipReasons[dependent] ??= $"It depends on step '{_pipeline.Nodes[index].Id}', which was skipped.";
                    }

                    if (--_waitingFor[dependent] == 0 && !_ending)
                    {
                        _ready.Enqueue(dependent);
                    }
                }
            }
            else
            {
                _allDone = false;
                if (!_ending)
                {
                    _ending = true;
                    _failure = new PipelineStepException(_pipeline.Nodes[index].Id, result.State, result.Error);
                    abortReason = $"Step '{_failure.StepId}' ended as {result.State}.";
                }
            }
        }

        // Outside the lock, because these can end other steps and come straight back here.
        StartReadySteps();
        if (abortReason is not null)
        {
            CancelSteps(abortReason);
        }

        if (finished)
        {
            Finish();
        }
    }

    /// <summary>Queues or skips every ready step.</summary>
    private void StartReadySteps()
    {
        lock (_gate)
        {
            // Skipping a step ends it at once, which leads back here. The outer call picks up what that made
            // ready, so a long chain of skipped steps doesn't become deep recursion.
            if (_starting)
            {
                return;
            }

            _starting = true;
        }

        while (true)
        {
            int index;
            string? skipReason;
            Exception? problem = null;
            lock (_gate)
            {
                if (!_ready.TryDequeue(out index))
                {
                    _starting = false;
                    return;
                }

                skipReason = _skipReasons[index];
                if (skipReason is null)
                {
                    try
                    {
                        skipReason = CheckConditions(_pipeline.Nodes[index]);
                    }
                    catch (Exception exception)
                    {
                        // Such as an empty value, which is neither true nor false.
                        problem = exception;
                    }
                }
            }

            if (problem is not null)
            {
                // The first move fails if the step was cancelled meanwhile.
                if (_tracker.TryMove(_steps[index], TaskRunState.Created, TaskRunState.WaitingForChildren))
                {
                    _tracker.TryMove(_steps[index], TaskRunState.WaitingForChildren, TaskRunState.Failed, problem.Message, problem);
                }
            }
            else if (skipReason is not null)
            {
                _tracker.TryMove(_steps[index], TaskRunState.Created, TaskRunState.Skipped, skipReason);
            }
            else if (_pipeline.Nodes[index].GetItems is not null)
            {
                new ForEachRun(_steps[index], _pipeline.Nodes[index], _values, _tracker, _enqueue, _maxItems).Start();
            }
            else
            {
                _enqueue(_steps[index]);
            }
        }
    }

    private string? CheckConditions(PipelineNode node)
    {
        foreach (var condition in node.Conditions)
        {
            var value = (bool)condition.GetValue(_values)!;
            if (value != condition.Required)
            {
                return $"Its '{condition.Name}' condition was {(value ? "true" : "false")}.";
            }
        }

        return null;
    }

    private void Finish()
    {
        BeginWaiting();
        if (_failure is not null)
        {
            _tracker.TryMove(this, TaskRunState.WaitingForChildren, TaskRunState.Failed, _failure.Message, _failure);
        }
        else if (!_allDone)
        {
            _tracker.TryMove(this, TaskRunState.WaitingForChildren, TaskRunState.Cancelled, CancelReason);
        }
        else
        {
            var (output, noOutputReason) = _pipeline.OutputIndex switch
            {
                null => (null, "Its definition names no output step."),
                { } index when _steps[index].Run.State == TaskRunState.Skipped =>
                    (null, $"Its output step '{_pipeline.Nodes[index].Id}' was skipped."),
                { } index => (_values.Outputs[index], (string?)null),
            };
            _tracker.TryMove(
                this, TaskRunState.WaitingForChildren, TaskRunState.Succeeded, output: output, noOutputReason: noOutputReason);
        }
    }

    // Normally done by Start. If the engine cancels everything first, Finish does it.
    private void BeginWaiting() => _tracker.TryMove(this, TaskRunState.Created, TaskRunState.WaitingForChildren);
}
