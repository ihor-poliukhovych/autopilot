namespace Autopilot.Core.Pool;

/// <summary>
/// Which running tasks are in the merge gate and so hold no agent slot (<c>pool.maxTasksInFlight</c>, ADR 0272), and which of them
/// want a slot back for a fix round. The task threads write it; the pool loop reads it and gives the slots. Thread-safe.
/// </summary>
internal sealed class GateSlotLedger
{
    private readonly Lock _lock = new();
    private readonly HashSet<string> _inGate = new(StringComparer.Ordinal);
    private readonly List<(string Id, TaskCompletionSource Granted)> _wanting = [];
    private readonly Queue<string> _left = new();
    private TaskCompletionSource _changed = NewSignal();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool Contains(string id)
    {
        lock (_lock)
        {
            return _inGate.Contains(id);
        }
    }

    /// <summary>The task enters the gate: its slot is free. True when it was not in the gate before.</summary>
    public bool Enter(string id)
    {
        lock (_lock)
        {
            var added = _inGate.Add(id);
            if (added)
            {
                _changed.TrySetResult();
            }

            return added;
        }
    }

    /// <summary>The task goes on with a step that is not the gate and takes its slot back at once, even over the limit. True when it was in the gate.</summary>
    public bool Leave(string id)
    {
        lock (_lock)
        {
            if (!_inGate.Remove(id))
            {
                return false;
            }

            _left.Enqueue(id);
            _changed.TrySetResult();
            return true;
        }
    }

    /// <summary>The task wants a slot for an agent step (a fix round). Completes when the pool has given it one; at once when it is not in the gate.</summary>
    public Task WantSlotAsync(string id, CancellationToken ct)
    {
        TaskCompletionSource granted;
        lock (_lock)
        {
            if (!_inGate.Contains(id))
            {
                return Task.CompletedTask;
            }

            granted = NewSignal();
            _wanting.Add((id, granted));
            _changed.TrySetResult();
        }

        return AwaitAsync(id, granted, ct);
    }

    private async Task AwaitAsync(string id, TaskCompletionSource granted, CancellationToken ct)
    {
        try
        {
            await granted.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_lock)
            {
                _wanting.RemoveAll(w => w.Id == id && ReferenceEquals(w.Granted, granted));
            }

            throw;
        }
    }

    /// <summary>The tasks that want a slot, oldest first.</summary>
    public IReadOnlyList<string> Wanting()
    {
        lock (_lock)
        {
            return [.. _wanting.Select(w => w.Id).Distinct(StringComparer.Ordinal)];
        }
    }

    /// <summary>Tasks that took their slot back without waiting since the last call.</summary>
    public IReadOnlyList<string> TakeLeft()
    {
        lock (_lock)
        {
            var left = _left.ToList();
            _left.Clear();
            return left;
        }
    }

    /// <summary>The pool gives the task a slot: it is no longer in the gate. Call before numbering the slot.</summary>
    public void Take(string id)
    {
        lock (_lock)
        {
            _inGate.Remove(id);
        }
    }

    /// <summary>Tells the task that waits that its slot is ready.</summary>
    public void Grant(string id)
    {
        lock (_lock)
        {
            foreach (var wait in _wanting.Where(w => w.Id == id).ToList())
            {
                _wanting.Remove(wait);
                wait.Granted.TrySetResult();
            }
        }
    }

    /// <summary>The task is gone (finished or stopped).</summary>
    public void Forget(string id)
    {
        lock (_lock)
        {
            _inGate.Remove(id);
        }
    }

    /// <summary>A task that completes at the next change (enter, leave, want). Taken at the start of a loop turn: a change before it is seen by that turn.</summary>
    public Task Watch()
    {
        lock (_lock)
        {
            if (_changed.Task.IsCompleted)
            {
                _changed = NewSignal();
            }

            return _changed.Task;
        }
    }
}
