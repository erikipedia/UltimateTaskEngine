namespace UltimateTaskEngine;

/// <summary>
/// Runs a step with <c>forEach</c>: one run of its task per item, a few at a time. The step's own run waits for
/// them, and ends with their outputs in the items' order. If an item doesn't succeed, the rest are cancelled and
/// the step fails.
/// </summary>
internal sealed class ForEachRun
{
    private readonly Lock _gate = new();
    private readonly TaskRunEntry _step;
    private readonly PipelineNode _node;
    private readonly PipelineValues _values;
    private readonly RunTracker _tracker;
    private readonly Action<TaskRunEntry> _enqueue;
    private readonly int _maxItems;
    private TaskRunEntry[] _items = [];
    private object?[] _outputs = [];
    private int _next;
    private int _unfinished;
    private bool _ending;
    private ForEachItemException? _failure;

    public ForEachRun(
        TaskRunEntry step, PipelineNode node, PipelineValues values, RunTracker tracker, Action<TaskRunEntry> enqueue, int maxItems)
    {
        _step = step;
        _node = node;
        _values = values;
        _tracker = tracker;
        _enqueue = enqueue;
        _maxItems = maxItems;
    }

    public void Start()
    {
        // Fails if the step was cancelled first; then there's nothing to do.
        if (!_tracker.TryMove(_step, TaskRunState.Created, TaskRunState.WaitingForChildren))
        {
            return;
        }

        IReadOnlyList<object?> items;
        try
        {
            items = _node.GetItems!(_values);
            if (items.Count > _maxItems)
            {
                throw new InvalidOperationException(
                    $"Step '{_node.Id}' has {items.Count} items, but at most {_maxItems} are allowed (TaskEngineOptions.MaxForEachItems).");
            }
        }
        catch (Exception exception)
        {
            _tracker.TryMove(_step, TaskRunState.WaitingForChildren, TaskRunState.Failed, exception.Message, exception);
            return;
        }

        if (items.Count == 0)
        {
            _tracker.TryMove(_step, TaskRunState.WaitingForChildren, TaskRunState.Succeeded, "The list is empty.", output: NewOutputs(0));
            return;
        }

        lock (_gate)
        {
            _outputs = new object?[items.Count];
            _unfinished = items.Count;

            // Every item gets its record now, so the history shows how many there are and which never ran.
            _items =
            [
                .. items.Select((item, i) => new TaskRunEntry(
                    _tracker.CreateRun(_node.Task.Name, _step.Run, $"{_node.Id}[{i}]"),
                    _node.Task,
                    () => _node.GetInput(_values.ForItem(item, i, items.Count)),
                    result => OnItemEnded(i, result))),
            ];
            foreach (var entry in _items)
            {
                _tracker.Add(entry);
            }
        }

        // Cancelling the step, by the pipeline or the engine, cancels its items. Runs at once if already cancelled.
        _step.CancellationToken.Register(() => CancelItems(_step.CancelReason));
        StartNext();
    }

    private void StartNext()
    {
        while (true)
        {
            TaskRunEntry entry;
            lock (_gate)
            {
                var running = _next - (_items.Length - _unfinished);
                if (_ending || _next >= _items.Length || running >= _node.Parallel)
                {
                    return;
                }

                entry = _items[_next++];
            }

            _enqueue(entry);
        }
    }

    private void OnItemEnded(int index, TaskRunResult result)
    {
        string? cancelReason = null;
        bool finished;
        lock (_gate)
        {
            _unfinished--;
            finished = _unfinished == 0;
            if (result.State == TaskRunState.Succeeded)
            {
                _outputs[index] = result.Output;
            }
            else if (!_ending)
            {
                // The first item that didn't succeed. Items cancelled by CancelItems don't get here, because it
                // marks the step as ending before it cancels them.
                _ending = true;
                _failure = new ForEachItemException(_node.Id, index, _items.Length, result.State, result.Error);
                cancelReason = $"Item {index} of step '{_node.Id}' ended as {result.State}.";
            }
        }

        // Outside the lock, because cancelling ends items, which comes straight back here.
        if (cancelReason is not null)
        {
            CancelItems(cancelReason);
        }

        if (finished)
        {
            Finish();
        }
        else
        {
            StartNext();
        }
    }

    private void CancelItems(string reason)
    {
        TaskRunEntry[] items;
        lock (_gate)
        {
            _ending = true;
            items = _items;
        }

        foreach (var item in items)
        {
            _tracker.Cancel(item, reason);
        }
    }

    private void Finish()
    {
        if (_failure is { } failure)
        {
            _tracker.TryMove(_step, TaskRunState.WaitingForChildren, TaskRunState.Failed, failure.Message, failure);
        }
        else if (_step.CancellationToken.IsCancellationRequested || _ending)
        {
            _tracker.TryMove(_step, TaskRunState.WaitingForChildren, TaskRunState.Cancelled, _step.CancelReason);
        }
        else
        {
            var outputs = NewOutputs(_outputs.Length);
            Array.Copy(_outputs, outputs, _outputs.Length);
            _tracker.TryMove(_step, TaskRunState.WaitingForChildren, TaskRunState.Succeeded, output: outputs);
        }
    }

    /// <summary>An array of the task's output type, so the step's output fits IReadOnlyList of it.</summary>
    private Array NewOutputs(int length) => Array.CreateInstance(_node.Task.OutputType, length);
}

/// <summary>A step with <c>forEach</c> failed because one of its items did.</summary>
public sealed class ForEachItemException : Exception
{
    internal ForEachItemException(string stepId, int index, int count, TaskRunState state, Exception? innerException)
        : base($"Item {index} of {count} in step '{stepId}' ended as {state}.", innerException)
    {
        StepId = stepId;
        Index = index;
        State = state;
    }

    /// <summary>The step.</summary>
    public string StepId { get; }

    /// <summary>The item that failed first, counting from 0.</summary>
    public int Index { get; }

    /// <summary>How that item ended.</summary>
    public TaskRunState State { get; }
}
