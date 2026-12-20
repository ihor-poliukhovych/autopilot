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

    [Fact]
    public void A_progress_whose_log_cannot_be_written_never_fails_the_gate()
    {
        var progress = new GateProgress(_ => throw new IOException("disk"), _ => { });

        progress.Note("anything");
        progress.Ended("x", "test", DateTimeOffset.UtcNow, "ended");
    }
}
