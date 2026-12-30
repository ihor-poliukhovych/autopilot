using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Jobs;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Scheduling;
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
    public void A_refused_start_is_logged_once_however_often_the_watchdog_looks()
    {
        var pool = new PoolService(_workspace, "demo");
        pool.Add("7");
        var watchdog = new PoolWatchdog(_state, pool, _ => false, () => throw new PoolStartRefusedException("the stop time has passed"), TimeSpan.FromMinutes(5));
        TwoSlotsInTheGateTest();
        var longAgo = _clock.GetUtcNow().AddDays(-3);
        _clock.Advance(TimeSpan.FromMinutes(10));

        for (var i = 0; i < 3; i++)
        {
            Assert.False(watchdog.Check(_clock.GetUtcNow(), longAgo));
            _clock.Advance(TimeSpan.FromMinutes(6));
        }

        Assert.Single(File.ReadAllLines(_state.PoolLogPath));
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
    private async Task<(PoolRunner Runner, Task Run, TaskCompletionSource Release)> StartSilentRunAsync(Func<bool> childAlive, TimeSpan? loopInterval = null)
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
                PollInterval = loopInterval ?? TimeSpan.FromHours(1),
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

    // ADR 0263: the timer still stops for a hung loop, but the run is not recovered while its process lives.
    [Fact]
    public async Task A_silent_loop_with_no_live_child_process_stops_the_timer_and_the_live_run_keeps_its_slot()
    {
        var (_, run, release) = await StartSilentRunAsync(() => false);
        var processStart = _clock.GetUtcNow().AddMinutes(-1);

        SilentForThirtyMinutes();
        var other = new PoolStateStore(_workspace, "demo") { ProcessStartedAt = _ => processStart };
        var released = other.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => true, 999);

        Assert.Empty(released);
        Assert.Equal("running", Assert.Single(_state.Slots()).State);
        // The last beat is from the start of the run plus the stale window of the loop, not from the last timer tick.
        Assert.True(_state.LastHeartbeat()!.Value.At <= new DateTimeOffset(2026, 12, 10, 18, 0, 0, TimeSpan.Zero) + PoolStateStore.DefaultStaleAfter);
        Assert.Equal(5, other.LiveWithOldBeat(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => true, 999)!.Value.Pid);

        release.SetResult();
        await run;
    }

    [Fact]
    public async Task A_failed_heartbeat_write_is_logged_once_and_the_next_tick_beats_again()
    {
        var (_, run, release) = await StartSilentRunAsync(() => true);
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

    [Fact]
    public async Task Failed_writes_of_a_turning_loop_write_one_line_until_the_next_tick()
    {
        var (_, run, release) = await StartSilentRunAsync(() => false, TimeSpan.FromMilliseconds(10));
        var attempts = 0;
        _state.FaultInBeat = () =>
        {
            Interlocked.Increment(ref attempts);
            throw new IOException("disk is full");
        };

        await Wait.UntilAsync(() => Volatile.Read(ref attempts) >= 5, "the loop to try five beats");

        var log = File.ReadAllLines(_state.PoolLogPath);
        _state.FaultInBeat = null;
        release.SetResult();
        await run;
        Assert.Contains("heartbeat write failed", Assert.Single(log));
    }

    // A real process other than the test's own, which lives until its input is closed.
    private static System.Diagnostics.Process StartWaitingProcess() => System.Diagnostics.Process.Start(
        new System.Diagnostics.ProcessStartInfo("git", "hash-object --stdin") { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false })!;

    private sealed class NoScheduler : IScheduler
    {
        public string Description => "no scheduler";

        public Task InstallAsync(ScheduledJob job, CancellationToken ct) => Task.CompletedTask;

        public Task<bool> RemoveAsync(string name, CancellationToken ct) => Task.FromResult(false);

        public Task<bool> ExistsAsync(string name, CancellationToken ct) => Task.FromResult(false);
    }

    private sealed class CountingLauncher : IJobLauncher
    {
        public int Launched { get; private set; }

        public int Launch(string fileName, IReadOnlyList<string> arguments, string workingDirectory) => ++Launched;
    }

    [Fact]
    public async Task The_watchdog_and_the_auto_start_leave_a_live_process_with_an_old_heartbeat_alone_and_say_so()
    {
        using var other = StartWaitingProcess();
        try
        {
            var pool = new PoolService(_workspace, "demo");
            pool.Add("7");
            var beat = DateTimeOffset.UtcNow.AddSeconds(5);
            _state.Beat(other.Id, beat);
            var now = beat.AddMinutes(10);
            var booted = beat.AddDays(-3);
            var starts = 0;
            var watchdog = new PoolWatchdog(_state, pool, ProjectRunLock.IsAlive, () => ++starts, TimeSpan.FromMinutes(5));

            Assert.False(watchdog.Check(now, booted));
            Assert.False(watchdog.Check(now.AddMinutes(20), booted));

            Assert.Equal(0, starts);
            var line = Assert.Single(File.ReadAllLines(_state.PoolLogPath));
            Assert.Contains("the process is alive but its heartbeat is old", line, StringComparison.Ordinal);
            Assert.Contains($"process {other.Id}", line, StringComparison.Ordinal);

            new Autopilot.Core.Workspace.WorkspaceSettings(_workspace).SetAutopilotMode(true);
            var launcher = new CountingLauncher();
            var auto = PoolAutoStart.TryStart(_state, pool, new PoolConfig(), new ScheduleService(_workspace, "demo", new NoScheduler()), launcher,
                "autopilot", [], "demo", _workspace.Root, _temp, "7", ProjectRunLock.IsAlive, now);
            Assert.False(auto.Started);
            Assert.Contains("the process is alive but its heartbeat is old", auto.Message, StringComparison.Ordinal);
            Assert.Equal(0, launcher.Launched);

            // The process really dies: the run is recovered as before.
            other.StandardInput.Close();
            await other.WaitForExitAsync();
            Assert.True(watchdog.Check(now.AddMinutes(40), booted));
            Assert.Equal(1, starts);
        }
        finally
        {
            if (!other.HasExited)
            {
                other.Kill();
            }
        }
    }

    [Fact]
    public void A_live_process_whose_start_cannot_be_read_is_recovered_by_the_age_of_its_beat()
    {
        var state = new PoolStateStore(_workspace, "demo") { ProcessStartedAt = _ => null };
        TwoSlotsInTheGateTest();
        _clock.Advance(TimeSpan.FromMinutes(40));

        Assert.False(state.IsRunAlive(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => true, 999));
        Assert.Equal(["970", "997"], state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => true, 999).Order());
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

        // The beats stopped an hour ago, so the lease of the lock ran out on the second run's clock.
        var later = new FakeTimeProvider(now + TimeSpan.FromHours(1));
        var refused = Assert.Throws<RunLockHeldException>(() => new ProjectRunLock(_workspace, _ => true, () => 999, later).Acquire("demo", "pool"));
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
