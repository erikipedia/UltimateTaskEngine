namespace UltimateTaskEngine;

/// <summary>Limits how many runs of one task type execute at once. Runs over the limit wait in line.</summary>
internal sealed class ConcurrencyLimiter(int limit)
{
    private readonly Lock _gate = new();
    private readonly Queue<TaskRunEntry> _waiting = new();
    private int _inUse;

    /// <summary>Takes a permit if one is free.</summary>
    public bool TryEnter()
    {
        lock (_gate)
        {
            if (_inUse == limit)
            {
                return false;
            }

            _inUse++;
            return true;
        }
    }

    /// <summary>Puts a run in line. Returns false if a permit was freed meanwhile, so there's no need to wait.</summary>
    public bool TryWait(TaskRunEntry entry)
    {
        lock (_gate)
        {
            if (_inUse < limit)
            {
                return false;
            }

            _waiting.Enqueue(entry);
            return true;
        }
    }

    /// <summary>Gives up a permit. Returns the next run in line, which now owns it, or null if nobody is waiting.</summary>
    public TaskRunEntry? Release()
    {
        lock (_gate)
        {
            // Passed on directly, so a newcomer can't jump the line.
            if (_waiting.TryDequeue(out var next))
            {
                return next;
            }

            _inUse--;
            return null;
        }
    }
}
