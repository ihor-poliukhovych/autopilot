using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Task 1001: a pool that dies leaves a line saying why, and a pool that is only silent is not taken for dead.</summary>
public sealed class PoolHeartbeatTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 10, 18, 0, 0, TimeSpan.Zero));

    public PoolHeartbeatTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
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

    private void TwoSlotsInTheGateTest()
    {
        var at = _clock.GetUtcNow();
        foreach (var id in new[] { "970", "997" })
        {
            _state.SetSlot(id, "running", "slot 1", at);
            _state.SetStage(id, PoolStages.Approve, 1, at);
            _state.SetStep(id, new GateStepNote("test", at, 120));
        }

        _state.Beat(100, at);
    }

    [Fact]
    public void A_start_after_an_unclean_stop_writes_one_pool_log_line_naming_both_slots_their_step_and_the_last_heartbeat()
    {
        TwoSlotsInTheGateTest();
        _clock.Advance(TimeSpan.FromMinutes(40));

        var interrupted = _state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => false, 1);

        Assert.Equal(["970", "997"], interrupted.Order());
        var line = Assert.Single(File.ReadAllLines(_state.PoolLogPath));
        Assert.Contains("last heartbeat 2026-12-10 18:00:00Z", line, StringComparison.Ordinal);
        Assert.Contains("970 (approve, step test since 2026-12-10 18:00:00Z)", line, StringComparison.Ordinal);
        Assert.Contains("997 (approve, step test since 2026-12-10 18:00:00Z)", line, StringComparison.Ordinal);
        Assert.Contains("reason: not known", line, StringComparison.Ordinal);
        Assert.StartsWith(_workspace.ProjectFolder("demo"), _state.PoolLogPath, StringComparison.Ordinal);
    }

    [Fact]
    public void A_clean_start_writes_no_pool_log_line()
    {
        _state.SetSlot("7", "waiting", "all slots are busy", _clock.GetUtcNow());

        Assert.Empty(_state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => false, 1));

        Assert.False(File.Exists(_state.PoolLogPath));
    }

    [Fact]
    public void The_reason_of_the_stop_is_in_the_log_and_next_to_interrupted_when_it_is_known()
    {
        TwoSlotsInTheGateTest();
        _state.NoteStop(100, "stopped by an update (deploy)", _clock.GetUtcNow());
        _clock.Advance(TimeSpan.FromMinutes(40));

        _state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => false, 1);

        Assert.Contains("reason: stopped by an update (deploy)", File.ReadAllText(_state.PoolLogPath), StringComparison.Ordinal);
        Assert.All(_state.Slots(), s =>
        {
            Assert.Equal("interrupted", s.State);
            Assert.Contains("(stopped by an update (deploy))", s.Detail, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void A_machine_that_started_after_the_last_heartbeat_is_named_as_a_host_restart()
    {
        TwoSlotsInTheGateTest();
        _clock.Advance(TimeSpan.FromMinutes(40));
        var booted = _clock.GetUtcNow().AddMinutes(-30);

        _state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => false, 1, booted);

        Assert.Contains("reason: host restart", File.ReadAllText(_state.PoolLogPath), StringComparison.Ordinal);
    }

    private sealed class FakeHostEvents(int pid, string text) : IHostEventLog
    {
        public string? Find(int asked, DateTimeOffset from, DateTimeOffset to) => asked == pid ? text : null;
    }

    // Task 1199: the machine stayed up, so the host's event log may say how the pool process ended.
    [Fact]
    public void A_stale_heartbeat_without_a_host_restart_takes_the_reason_from_the_event_log_for_the_old_pid()
    {
        TwoSlotsInTheGateTest();
        _clock.Advance(TimeSpan.FromMinutes(40));
        _state.HostEvents = new FakeHostEvents(100, "Resource-Exhaustion-Detector event for pid 100: out of memory");
        var booted = _clock.GetUtcNow().AddDays(-3);

        _state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => false, 1, booted);

        var line = Assert.Single(File.ReadAllLines(_state.PoolLogPath));
        Assert.EndsWith("reason: Resource-Exhaustion-Detector event for pid 100: out of memory", line, StringComparison.Ordinal);
        Assert.All(_state.Slots(), s => Assert.Contains("out of memory", s.Detail, StringComparison.Ordinal));
    }

    [Fact]
    public void The_watchdog_starts_the_pool_once_when_the_heartbeat_is_stale_and_the_host_did_not_restart_and_logs_it()
    {
        var pool = new PoolService(_workspace, "demo");
        pool.Add("7");
        var starts = 0;
        var watchdog = new PoolWatchdog(_state, pool, _ => false, () => ++starts, TimeSpan.FromMinutes(5));
        TwoSlotsInTheGateTest();
        var longAgo = _clock.GetUtcNow().AddDays(-3);

        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.False(watchdog.Check(_clock.GetUtcNow(), longAgo)); // a fresh heartbeat: nothing happens
        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.False(watchdog.Check(_clock.GetUtcNow(), _clock.GetUtcNow().AddMinutes(-1))); // the host restarted: not the watchdog's case
        Assert.Equal(0, starts);

        Assert.True(watchdog.Check(_clock.GetUtcNow(), longAgo));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(watchdog.Check(_clock.GetUtcNow(), longAgo)); // the new run has not beaten yet: no second start

        Assert.Equal(1, starts);
        var line = Assert.Single(File.ReadAllLines(_state.PoolLogPath));
        Assert.Contains("restarted by watchdog", line, StringComparison.Ordinal);
        Assert.Contains("last heartbeat 2026-12-10 18:00:00Z", line, StringComparison.Ordinal);
    }

    [Fact]
    public void A_usage_limit_pause_is_named_as_the_reason()
    {
        TwoSlotsInTheGateTest();
        _clock.Advance(TimeSpan.FromMinutes(40));
        _state.Pause(Evals.UsageLimit.Reason, _clock.GetUtcNow().AddHours(1), _clock.GetUtcNow());

        _state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => false, 1);

        Assert.Contains("reason: usage-limit stop", File.ReadAllText(_state.PoolLogPath), StringComparison.Ordinal);
    }

    [Fact]
    public void The_last_heartbeat_stays_after_the_run_ended_and_after_a_dead_run_was_cleaned_up()
    {
        Assert.Null(_state.LastHeartbeat());
        _state.Beat(100, _clock.GetUtcNow());
        _clock.Advance(TimeSpan.FromMinutes(10));
        _state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => false, 1);

        var last = _state.LastHeartbeat();

        Assert.Empty(_state.Beats());
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 18, 0, 0, TimeSpan.Zero), last!.Value.At);
        Assert.Equal(100, last.Value.Pid);
    }

    // The run's loop waits the shorter of the two intervals in real time, ten minutes here, so it does not turn during
    // these tests, however slow the machine: only the timer on the fake clock can keep the beat fresh.
    private async Task<(PoolRunner Runner, Task Run, TaskCompletionSource Release)> StartSilentRunAsync(Func<bool> childAlive)
    {
        const int pid = 5;
        var pool = new PoolService(_workspace, "demo");
        pool.Add("7");
        var release = new TaskCompletionSource();
        var runner = new PoolRunner(pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => true, () => pid, _clock), "demo",
            async (id, _) => { await release.Task; return new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id); },
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Unattended = true },
                State = _state,
                Clock = _clock,
                IsProcessAlive = _ => true,
                CurrentPid = () => pid,
                PollInterval = TimeSpan.FromHours(1),
                HeartbeatInterval = TimeSpan.FromMinutes(10),
                ChildProcessAlive = childAlive,
            });
        var run = runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);
        await Wait.UntilAsync(() => _state.Slots().Any(s => s.State == "running"), "the task to hold its slot");
        runner.ReportStep("7", new GateStepNote("test", _clock.GetUtcNow(), 120));
        return (runner, run, release);
    }

    private void SilentForThirtyMinutes()
    {
        for (var i = 0; i < 60; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task A_pool_whose_step_prints_nothing_for_30_minutes_but_whose_child_process_is_alive_is_not_marked_interrupted()
    {
        var (_, run, release) = await StartSilentRunAsync(() => true);

        SilentForThirtyMinutes();
        var released = new PoolStateStore(_workspace, "demo").ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => true, 999);

        Assert.Empty(released);
        Assert.Equal("running", Assert.Single(_state.Slots()).State);
        Assert.Equal(_clock.GetUtcNow(), _state.LastHeartbeat()!.Value.At);
        Assert.False(File.Exists(_state.PoolLogPath));

        release.SetResult();
        await run;
        Assert.Empty(_state.Beats());
    }

    // Task 1206 (ADR 0260) replaces the rule of ADR 0160 that this test used to pin ("a silent loop with no child process stops
    // the timer, so the slot is interrupted"): the timer now beats for the whole run, so such a run is not found dead.
    [Fact]
    public async Task A_silent_loop_with_no_live_child_process_keeps_the_timer_beating_so_the_slot_stays_running()
    {
        var (_, run, release) = await StartSilentRunAsync(() => false);

        SilentForThirtyMinutes();
        var released = new PoolStateStore(_workspace, "demo").ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => true, 999);

        Assert.Empty(released);
        Assert.Equal("running", Assert.Single(_state.Slots()).State);
        Assert.Equal(_clock.GetUtcNow(), _state.LastHeartbeat()!.Value.At);

        release.SetResult();
        await run;
    }

    [Fact]
    public async Task A_failed_heartbeat_write_is_logged_once_and_the_next_tick_beats_again()
    {
        var (_, run, release) = await StartSilentRunAsync(() => false);
        var first = _state.LastHeartbeat()!.Value.At;
        var failed = false;
        _state.FaultInBeat = () =>
        {
            if (!failed)
            {
                failed = true;
                throw new SqliteException("database is locked", 5);
            }
        };

        _clock.Advance(TimeSpan.FromMinutes(10)); // the tick whose write fails
        Assert.Equal(first, _state.LastHeartbeat()!.Value.At);
        var log = File.ReadAllLines(_state.PoolLogPath);
        Assert.Single(log);
        Assert.Contains("heartbeat write failed", log[0]);
        Assert.Contains("SqliteException", log[0]);

        _clock.Advance(TimeSpan.FromMinutes(10)); // the next tick writes
        Assert.Equal(_clock.GetUtcNow(), _state.LastHeartbeat()!.Value.At);
        Assert.Single(File.ReadAllLines(_state.PoolLogPath));

        release.SetResult();
        await run;
    }

    private static DateTimeOffset StartOfThisProcess()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        return new DateTimeOffset(self.StartTime.ToUniversalTime());
    }

    [Fact]
    public void A_live_process_that_started_before_its_old_beat_counts_as_alive_and_its_work_is_left_alone()
    {
        var pid = Environment.ProcessId;
        var beat = StartOfThisProcess() + TimeSpan.FromSeconds(1);
        var now = beat + TimeSpan.FromHours(1);
        _state.SetSlot("7", "running", "slot 1", beat);
        _state.Beat(pid, beat);
        var lockClock = new FakeTimeProvider(now);
        using var held = new ProjectRunLock(_workspace, _ => true, () => pid, lockClock).Acquire("demo", "pool");

        Assert.True(_state.IsRunAlive(now, PoolStateStore.DefaultStaleAfter, _ => true, 999));
        Assert.Empty(_state.ReleaseDead(now, PoolStateStore.DefaultStaleAfter, _ => true, 999));
        Assert.Equal("running", Assert.Single(_state.Slots()).State);
        Assert.Single(_state.Beats());
        Assert.False(File.Exists(_state.PoolLogPath));
        Assert.Equal(pid, _state.LiveWithOldBeat(now, PoolStateStore.DefaultStaleAfter, _ => true, 999)!.Value.Pid);

        var refused = Assert.Throws<RunLockHeldException>(() => new ProjectRunLock(_workspace, _ => true, () => 999, lockClock).Acquire("demo", "pool"));
        Assert.Contains("the process is alive but its heartbeat is old", refused.Message);
        Assert.Contains("last heartbeat", refused.Message);
    }

    [Fact]
    public void A_live_pid_that_started_after_the_first_beat_is_a_reused_pid_and_counts_as_dead()
    {
        var pid = Environment.ProcessId;
        var beat = StartOfThisProcess() - TimeSpan.FromDays(1);
        var now = beat + TimeSpan.FromHours(1);
        _state.SetSlot("7", "running", "slot 1", beat);
        _state.Beat(pid, beat);

        Assert.False(_state.IsRunAlive(now, PoolStateStore.DefaultStaleAfter, _ => true, 999));
        Assert.Null(_state.LiveWithOldBeat(now, PoolStateStore.DefaultStaleAfter, _ => true, 999));
        Assert.Equal(["7"], _state.ReleaseDead(now, PoolStateStore.DefaultStaleAfter, _ => true, 999));
        Assert.Equal("interrupted", Assert.Single(_state.Slots()).State);
    }
}
