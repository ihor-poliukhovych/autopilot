using Autopilot.Core.Facts;
using Autopilot.Core.Pool;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>The line a running slot shows (task 919): the stage, the gate command, its minutes and its limit.</summary>
public sealed class PoolSlotStepTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    [Fact]
    public async Task With_a_limit_of_1_the_second_gate_logs_the_wait_and_starts_only_after_the_first_ends()
    {
        var slots = new GateTestSlots();
        var lines = new List<string>();
        var first = await slots.AcquireAsync(1, () => lines.Add("first " + GateTestSlots.WaitingText), CancellationToken.None);

        var second = slots.AcquireAsync(1, () => lines.Add("second " + GateTestSlots.WaitingText), CancellationToken.None);
        Assert.False(second.IsCompleted);
        Assert.Equal(["second waiting for another gate's tests"], lines);

        first.Dispose();
        using var lease = await second.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(lines);
    }

    [Fact]
    public async Task With_a_limit_of_2_two_gates_run_their_tests_together_without_a_wait_line()
    {
        var slots = new GateTestSlots();
        var lines = new List<string>();
        using var first = await slots.AcquireAsync(2, () => lines.Add("wait"), CancellationToken.None);
        using var second = await slots.AcquireAsync(2, () => lines.Add("wait"), CancellationToken.None);

        Assert.Empty(lines);
    }

    [Fact]
    public async Task A_cancelled_waiting_gate_leaves_the_queue_and_its_slot_goes_to_the_next()
    {
        var slots = new GateTestSlots();
        var first = await slots.AcquireAsync(1, null, CancellationToken.None);
        using var cancel = new CancellationTokenSource();
        var cancelled = slots.AcquireAsync(1, null, cancel.Token);
        var next = slots.AcquireAsync(1, null, CancellationToken.None);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        first.Dispose();

        using var lease = await next.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void A_gate_slot_with_a_step_reads_the_command_its_minutes_and_the_timeout()
    {
        var slot = new PoolSlot("1", "running", "slot 1", T0, PoolStages.Approve, 1, T0.AddMinutes(5), new GateStepNote("test", T0.AddMinutes(8), 120));

        Assert.Equal("approve: test, 42 min (timeout 120 min)", PoolSlotText.Describe(slot, T0.AddMinutes(50)));
    }

    [Fact]
    public void A_slot_without_a_step_reads_the_stage_and_its_minutes()
    {
        var slot = new PoolSlot("1", "running", "slot 1", T0, "reviewer round 2", 1, T0.AddMinutes(10));

        Assert.Equal("reviewer round 2, 3 min", PoolSlotText.Describe(slot, T0.AddMinutes(13).AddSeconds(40)));
        Assert.Equal("gate", PoolSlotText.Describe(slot with { Stage = "gate", StageSince = null }, T0));
    }

    [Fact]
    public void A_waiting_slot_or_one_without_a_stage_has_no_line()
    {
        Assert.Null(PoolSlotText.Describe(new PoolSlot("1", "waiting", "shares a path", T0, PoolStages.Approve), T0));
        Assert.Null(PoolSlotText.Describe(new PoolSlot("1", "running", "slot 1", T0), T0));
    }

    [Fact]
    public void The_step_is_stored_with_the_slot_and_a_new_stage_clears_it()
    {
        var state = new PoolStateStore(new Ws(Path.Combine(_temp, "ws")), "demo");
        state.SetSlot("1", "running", "slot 1", T0);
        state.SetStage("1", PoolStages.Approve, 1, T0.AddMinutes(1));

        state.SetStep("1", new GateStepNote("build", T0.AddMinutes(2), 30));
        var slot = Assert.Single(state.Slots());
        Assert.Equal(new GateStepNote("build", T0.AddMinutes(2), 30), slot.Step);
        Assert.Equal(PoolStages.Approve, slot.Stage);

        state.SetStep("1", null);
        Assert.Null(Assert.Single(state.Slots()).Step);

        state.SetStep("1", new GateStepNote("test", T0.AddMinutes(3), 30));
        state.SetStage("1", PoolStages.Review(2), 1, T0.AddMinutes(9));
        Assert.Null(Assert.Single(state.Slots()).Step);
    }

    [Fact]
    public void Progress_writes_lines_with_the_command_and_limit_and_reports_the_step()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T0);
        var lines = new List<string>();
        var steps = new List<GateStepNote?>();
        var progress = new GateProgress(lines.Add, steps.Add, clock);

        var started = progress.Started("gate-head", "test", "dotnet test --no-build", TimeSpan.FromMinutes(120));
        clock.Advance(TimeSpan.FromMinutes(42));
        progress.Ended("gate-head", "test", started, "timed out");

        Assert.Equal(
            ["2026-12-08 10:00:00Z gate-head test started (limit 120 min): dotnet test --no-build",
             "2026-12-08 10:42:00Z gate-head test timed out after 42 min"],
            lines);
        Assert.Equal([new GateStepNote("test", T0, 120), null], steps);
    }

    [Fact]
    public void With_two_test_projects_running_at_once_the_slot_shows_the_one_still_running_until_both_ended()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T0);
        var steps = new List<GateStepNote?>();
        var progress = new GateProgress(_ => { }, steps.Add, clock);

        var first = progress.Started("gate-head", "test", "dotnet test a", TimeSpan.FromMinutes(120));
        clock.Advance(TimeSpan.FromMinutes(1));
        var second = progress.Started("gate-head", "test", "dotnet test b", TimeSpan.FromMinutes(120));
        clock.Advance(TimeSpan.FromMinutes(5));
        progress.Ended("gate-head", "test", second, "ended with exit code 0");
        progress.Ended("gate-head", "test", first, "ended with exit code 0");

        Assert.Equal(
            [new GateStepNote("test", T0, 120), new GateStepNote("test", T0.AddMinutes(1), 120), new GateStepNote("test", T0, 120), null],
            steps);
    }

    private (GateProgress Progress, Microsoft.Extensions.Time.Testing.FakeTimeProvider Clock, List<string> Lines, List<string> Pool, string RunFolder) SlowWatch(Func<string>? machine = null)
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T0);
        var lines = new List<string>();
        var pool = new List<string>();
        var runFolder = Path.Combine(_temp, "run");
        var watch = new SlowStepWatch(Path.Combine(_temp, "times.json"), runFolder, machine ?? (() => "cpu load 93%, free memory 1.2 GB"));
        return (new GateProgress(lines.Add, _ => { }, clock, slowSteps: watch, reportSlow: pool.Add), clock, lines, pool, runFolder);
    }

    private static void RunStep(GateProgress progress, Microsoft.Extensions.Time.Testing.FakeTimeProvider clock, TimeSpan took, string command = "dotnet test core")
    {
        var started = progress.Started("gate-head", "test", command, TimeSpan.FromMinutes(120));
        clock.Advance(took);
        progress.Ended("gate-head", "test", started, "ended with exit code 0");
    }

    [Fact]
    public void A_step_three_times_the_median_writes_one_slow_step_line_and_one_near_it_writes_none()
    {
        var (progress, clock, lines, pool, runFolder) = SlowWatch();
        foreach (var minutes in new[] { 10, 11, 12, 10 })
        {
            RunStep(progress, clock, TimeSpan.FromMinutes(minutes));
        }

        RunStep(progress, clock, TimeSpan.FromMinutes(12));
        Assert.DoesNotContain(lines, l => l.Contains("slow step", StringComparison.Ordinal));

        RunStep(progress, clock, TimeSpan.FromMinutes(33));

        var slow = Assert.Single(lines, l => l.Contains("slow step", StringComparison.Ordinal));
        Assert.Contains("gate-head test took 33 min 0 s", slow, StringComparison.Ordinal);
        Assert.Contains("median of the last 5 runs 11 min 0 s", slow, StringComparison.Ordinal);
        Assert.Contains("cpu load 93%, free memory 1.2 GB", slow, StringComparison.Ordinal);
        Assert.Single(pool);
        var stored = Assert.Single(SlowStepWatch.Read(runFolder));
        Assert.Equal(33 * 60, stored.Seconds);
        Assert.Equal(11 * 60, stored.MedianSeconds);
    }

    [Fact]
    public void Commands_that_differ_only_in_the_trx_results_folder_share_one_history()
    {
        var (progress, clock, lines, _, _) = SlowWatch();
        static string Command(string id) => $"dotnet test \"core.csproj\" --logger trx --results-directory \"C:/w/worktrees/{id}-gate-head-trx-{id}/p0\" -c Release";
        foreach (var id in new[] { "a1", "b2", "c3", "d4" })
        {
            RunStep(progress, clock, TimeSpan.FromMinutes(10), Command(id));
        }

        Assert.DoesNotContain(lines, l => l.Contains("slow step", StringComparison.Ordinal));

        RunStep(progress, clock, TimeSpan.FromMinutes(31), Command("e5"));

        Assert.Single(lines, l => l.Contains("slow step", StringComparison.Ordinal));
    }

    [Fact]
    public void With_fewer_than_three_earlier_runs_no_slow_step_line_is_written_and_a_failing_machine_read_is_swallowed()
    {
        var (progress, clock, lines, pool, runFolder) = SlowWatch(() => throw new InvalidOperationException("no counters"));
        RunStep(progress, clock, TimeSpan.FromMinutes(1));
        RunStep(progress, clock, TimeSpan.FromMinutes(1));
        RunStep(progress, clock, TimeSpan.FromMinutes(50));

        Assert.DoesNotContain(lines, l => l.Contains("slow step", StringComparison.Ordinal));
        Assert.Empty(pool);

        RunStep(progress, clock, TimeSpan.FromMinutes(60));

        Assert.Contains("cpu load unknown, free memory unknown", Assert.Single(lines, l => l.Contains("slow step", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Single(SlowStepWatch.Read(runFolder));
    }

    [Fact]
    public void A_progress_whose_log_cannot_be_written_never_fails_the_gate()
    {
        var progress = new GateProgress(_ => throw new IOException("disk"), _ => { });

        progress.Note("anything");
        progress.Ended("x", "test", DateTimeOffset.UtcNow, "ended");
    }
}
