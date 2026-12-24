namespace Autopilot.Core.Facts;

/// <summary>
/// Caps how many gate test steps run at once on this machine (<c>gate.maxConcurrentTestSteps</c>, ADR 0262). A gate takes a
/// slot for its whole test step; its own test projects still run in parallel inside it. Waiting gates start in the order they
/// asked. The slot is released when the step ends, fails, times out or is cancelled.
/// </summary>
public sealed class GateTestSlots
{
    /// <summary>The line a gate writes to <c>gate-progress.txt</c> while it waits for a slot.</summary>
    public const string WaitingText = "waiting for another gate's tests";

    /// <summary>The slots every gate of this process shares.</summary>
    public static GateTestSlots Shared { get; } = new();

    private readonly Lock _lock = new();
    private readonly Queue<(TaskCompletionSource Source, int Limit)> _waiters = new();
    private int _active;

    /// <summary>
    /// Waits until fewer than <paramref name="limit"/> test steps run, then takes a slot. <paramref name="onWait"/> is called once
    /// when the caller has to wait. Dispose the result to release the slot.
    /// </summary>
    public async Task<IDisposable> AcquireAsync(int limit, Action? onWait, CancellationToken ct)
    {
        limit = Math.Max(1, limit);
        TaskCompletionSource source;
        lock (_lock)
        {
            if (_active < limit && _waiters.Count == 0)
            {
                _active++;
                return new Lease(this);
            }

            source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Enqueue((source, limit));
        }

        try { onWait?.Invoke(); }
        catch (Exception) { /* a failed log line never holds the gate */ }

        await using var _ = ct.Register(() => source.TrySetCanceled(ct)).ConfigureAwait(false);
        await source.Task.ConfigureAwait(false);
        return new Lease(this);
    }

    private void Release()
    {
        lock (_lock)
        {
            _active--;
            while (_waiters.TryPeek(out var next) && (next.Source.Task.IsCompleted || next.Limit > _active))
            {
                _waiters.Dequeue();
                if (next.Source.TrySetResult())
                {
                    _active++;
                }
            }
        }
    }

    private sealed class Lease(GateTestSlots owner) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release();
            }
        }
    }
}
