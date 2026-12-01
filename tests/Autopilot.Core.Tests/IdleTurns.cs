using Autopilot.TestSupport;

namespace Autopilot.Core.Tests;

/// <summary>
/// The turns of the pool's background triage step in which it started nothing (PoolRunOptions.TriageAheadIdle). A test
/// waits for such a turn to know that the step has looked at the queue and left it alone.
/// </summary>
internal sealed class IdleTurns
{
    private readonly Lock _gate = new();
    private readonly List<Waiter> _waiters = [];

    public void Turn(IReadOnlyList<string> queued, int running)
    {
        lock (_gate)
        {
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                var waiter = _waiters[i];
                if (waiter.Matches(queued, running) && --waiter.Left == 0)
                {
                    _waiters.RemoveAt(i);
                    waiter.Seen.SetResult();
                }
            }
        }
    }

    /// <summary>
    /// Completes after two matching turns that end after this call. A turn that is under way when the test asks may
    /// have looked before the thing the test just did; the second one started after it.
    /// </summary>
    public Task NextAsync(Func<IReadOnlyList<string>, int, bool> matches, string what)
    {
        var waiter = new Waiter(matches);
        lock (_gate)
        {
            _waiters.Add(waiter);
        }

        return Wait.ForAsync(waiter.Seen.Task, what);
    }

    private sealed class Waiter(Func<IReadOnlyList<string>, int, bool> matches)
    {
        public Func<IReadOnlyList<string>, int, bool> Matches { get; } = matches;

        public int Left { get; set; } = 2;

        public TaskCompletionSource Seen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
