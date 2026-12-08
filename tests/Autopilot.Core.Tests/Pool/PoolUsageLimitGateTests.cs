using System.Collections.Concurrent;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Workspace;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0127: a usage limit pauses the whole pool before any step starts and does not count against the task budget.</summary>
public sealed class PoolUsageLimitGateTests : IDisposable
{
    private const string LimitMessage = "You've hit your 5-hour limit · resets 8:20pm (Europe/Warsaw)";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 7, 18, 16, 0, TimeSpan.Zero));

    public PoolUsageLimitGateTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private Task<PoolRunResult> Run(FakeTasks tasks, Func<string, CancellationToken, Task<ImplementResult>> implement, int slots) =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo", implement,
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Unattended = true, Concurrency = slots },
                Tasks = tasks,
                State = _state,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

    [Fact]
    public void The_warsaw_reset_time_is_one_hour_after_the_clock_in_utc()
    {
        var at = UsageLimit.ParseResetTime(LimitMessage, _clock);

        Assert.Equal(new DateTimeOffset(2026, 12, 7, 19, 20, 0, TimeSpan.Zero), at);
    }

    [Fact]
    public async Task No_slot_starts_an_agent_step_after_one_slot_hits_the_limit()
    {
        foreach (var id in new[] { "1", "2", "3", "4" })
        {
            _pool.Add(id);
        }

        var started = new ConcurrentBag<string>();
        var limitHit = new TaskCompletionSource();
        var tasks = new FakeTasks
        {
            // Tasks 2 to 4 are between steps: they wait here until slot 1 has hit the limit.
            Release = async (id, ct) =>
            {
                if (id != "1")
                {
                    await limitHit.Task.WaitAsync(ct);
                }

                return null;
            },
        };

        Task<ImplementResult> Implement(string id, CancellationToken ct)
        {
            started.Add(id);
            return Task.FromResult(new ImplementResult(id, ImplementOutcome.Failed, LimitMessage));
        }

        var run = Run(tasks, Implement, 4);
        await Wait.UntilAsync(() => _state.CurrentPause() is not null || run.IsCompleted, "the limit pause");
        limitHit.SetResult();
        var result = await Wait.ForAsync(run, "the pool run to end");

        Assert.Equal(["1"], started.ToArray());
        var pause = _state.CurrentPause();
        Assert.NotNull(pause);
        Assert.True(pause.IsUsageLimit);
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 19, 20, 0, TimeSpan.Zero), pause.RetryAt);
        Assert.Contains(result.NotReached, line => line.Contains("Paused: usage limit, resumes at", StringComparison.Ordinal));
        Assert.NotNull(result.StoppedBecause);
    }

    [Fact]
    public async Task A_run_that_failed_with_the_limit_is_not_counted_in_the_task_budget()
    {
        _pool.Add("1");

        var run = Run(new FakeTasks(), (id, _) => Task.FromResult(new ImplementResult(id, ImplementOutcome.Failed, LimitMessage)), 1);
        await Wait.ForAsync(run, "the pool run to end");

        var use = TaskBudget.Of(_state, new PoolBudgetConfig(), "1", _clock.GetUtcNow());
        Assert.Equal(0, use.Runs);
    }

    [Fact]
    public void A_short_pause_does_not_shorten_a_usage_limit_pause()
    {
        var now = _clock.GetUtcNow();
        var reset = now.AddHours(1).AddMinutes(4);
        _state.Pause(UsageLimit.Reason, reset, now);

        _state.Pause("The service is overloaded (529).", now.AddMinutes(5), now.AddMinutes(1));

        var pause = _state.CurrentPause();
        Assert.NotNull(pause);
        Assert.True(pause.IsUsageLimit);
        Assert.Equal(reset, pause.RetryAt);
    }

    [Fact]
    public void A_later_usage_limit_moves_the_end_later_and_an_earlier_one_does_not_move_it_back()
    {
        var now = _clock.GetUtcNow();
        _state.Pause(UsageLimit.Reason, now.AddHours(1), now);

        _state.Pause(UsageLimit.Reason, now.AddMinutes(10), now);
        Assert.Equal(now.AddHours(1), _state.CurrentPause()!.RetryAt);

        _state.Pause(UsageLimit.Reason, now.AddHours(5), now);
        Assert.Equal(now.AddHours(5), _state.CurrentPause()!.RetryAt);
    }

    [Fact]
    public void A_short_pause_replaces_a_usage_limit_pause_that_has_ended()
    {
        var now = _clock.GetUtcNow();
        _state.Pause(UsageLimit.Reason, now.AddMinutes(-5), now.AddHours(-5));

        _state.Pause("The service is overloaded (529).", now.AddMinutes(5), now);

        Assert.False(_state.CurrentPause()!.IsUsageLimit);
    }
}
