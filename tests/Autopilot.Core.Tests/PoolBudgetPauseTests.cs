using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>A budget pause that a person removes at once: the run resumes from it and does not stay stopped.</summary>
public sealed class PoolBudgetPauseTests : IDisposable
{
    /// <summary>
    /// A fake clock that runs a check at every look at the time until the check says it is done. Looks wait for each
    /// other, so whichever thread looks first after the state changed is the one that acts on it.
    /// </summary>
    private sealed class HookedClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private readonly object _gate = new();
        private Func<bool>? _onLook;
        private bool _inside;

        public void Arm(Func<bool> onLook)
        {
            lock (_gate) { _onLook = onLook; }
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                if (_onLook is { } check && !_inside)
                {
                    _inside = true;
                    try
                    {
                        if (check())
                        {
                            _onLook = null;
                        }
                    }
                    finally
                    {
                        _inside = false;
                    }
                }
            }

            return base.GetUtcNow();
        }
    }

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly PoolRunEventStore _events;
    private readonly HookedClock _clock = new(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero));

    public PoolBudgetPauseTests()
    {
        _clock.SetLocalTimeZone(TimeZoneInfo.Utc);
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
        _events = new PoolRunEventStore(_workspace, "demo");
        _pool.Add("1");
        _pool.Add("2");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    [Fact]
    public async Task A_budget_pause_a_person_removes_before_the_run_looks_again_still_lets_the_run_resume()
    {
        // Task 1 holds the one slot, so the run stays and task 2 is queued. Once task 1 runs, the usage is at the limit
        // and the pool pauses before task 2. The person's "Resume now" comes right after the pause is written, before
        // the run has looked at the store again (the first look at the clock after the pause is the run's own event record).
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        double? usage = null;
        var tasks = new FakeTasks();
        tasks.Infos["1"] = new PoolTaskInfo("Task 1", "Body", ["src/1/**"], []);
        tasks.Infos["2"] = new PoolTaskInfo("Task 2", "Body", ["src/2/**"], []);
        var run = new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            async (id, ct) =>
            {
                if (id == "1")
                {
                    started.TrySetResult();
                    await release.Task.WaitAsync(ct);
                }

                return new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id);
            },
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Unattended = true, Concurrency = 1 },
                Tasks = tasks,
                State = _state,
                Events = _events,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
                UsagePercent = () => { lock (tasks) { return usage; } },
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        await Wait.ForAsync(started.Task, "task 1 to start");
        lock (tasks) { usage = 95; }
        _clock.Arm(ResumeOnceBudgetPaused);

        await Wait.UntilAsync(() => _events.OfKind(PoolRunEvent.Resume).Count > 0, "the run to resume from the removed pause");
        await Wait.UntilAsync(() => _events.OfKind(PoolRunEvent.PauseBudget).Count >= 2 && _state.CurrentPause() is not null, "the second budget pause");

        lock (tasks) { usage = null; }
        Assert.True(_state.Resume());
        release.SetResult();
        var result = await Wait.ForAsync(run, "the run to end");
        Assert.Equal(["1", "2"], result.Done.Select(d => d.WorkItemId).Order(StringComparer.Ordinal));
    }

    // Removes the budget pause once it is there (done); until then the clock asks again at its next look.
    private bool ResumeOnceBudgetPaused()
    {
        if (_state.CurrentPause() is { } pause && !PoolStateStore.IsPersonPause(pause))
        {
            Assert.True(_state.Resume());
            return true;
        }

        return false;
    }
}
