using Autopilot.Core.Config;
using Autopilot.Core.Pool;

namespace Autopilot.Core.Tests;

/// <summary>#523: every task that waits is put in one of four groups, with a reason code, by one function.</summary>
public sealed class PoolWaitingTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private static ParkedTask Parked(string reason, string? category = null) => new("7", category, reason, At);

    private static PoolSlot Waiting(string detail) => new("7", "waiting", detail, At);

    [Theory]
    [InlineData("contracts")]
    [InlineData("stored-data")]
    [InlineData("rules")]
    [InlineData("settings")]
    [InlineData("secrets")]
    [InlineData("paid")]
    public void An_owner_only_category_waits_for_you(string category)
    {
        var r = PoolWaiting.Classify("7", "parked", Parked("Triage says the question is about it.", category), null, null, false);
        Assert.Equal(PoolWaitGroup.You, r.Group);
        Assert.Equal(PoolWaitCodes.OwnerOnly, r.Code);
        Assert.Equal("parked: " + category, r.Text);
    }

    [Fact]
    public void Retries_used_up_wait_for_you()
    {
        var r = PoolWaiting.Classify("7", "parked", Parked("It failed 2 time(s) and the retries are used up: The merge gate rejected the change (2 finding(s))."), null, null, false);
        Assert.Equal(PoolWaitGroup.You, r.Group);
        Assert.Equal(PoolWaitCodes.RetriesUsed, r.Code);
    }

    [Fact]
    public void A_merge_that_broke_the_build_is_a_gate_finding_for_you()
    {
        var r = PoolWaiting.Classify("7", "parked", Parked("Build or tests failed after merging task 7 into integration/x; the merge was undone."), null, null, false);
        Assert.Equal(PoolWaitGroup.You, r.Group);
        Assert.Equal(PoolWaitCodes.GateFinding, r.Code);
    }

    [Fact]
    public void A_question_the_master_could_not_settle_waits_for_your_answer()
    {
        var r = PoolWaiting.Classify("7", "parked", Parked("The task is still not ready after the master's answer. Triage says needs-human: too large.", "other"), null, null, true);
        Assert.Equal(PoolWaitGroup.You, r.Group);
        Assert.Equal(PoolWaitCodes.Question, r.Code);
        Assert.StartsWith("your answer needed: ", r.Text);
    }

    [Fact]
    public void A_failed_dependency_waits_for_that_task_and_names_it()
    {
        var r = PoolWaiting.Classify("7", "parked", Parked("It depends on a task that did not finish (task 314 was not completed)."), null, null, false);
        Assert.Equal(PoolWaitGroup.OtherTask, r.Group);
        Assert.Equal(PoolWaitCodes.DependencyFailed, r.Code);
        Assert.Equal("314", r.WaitsFor);
        Assert.Equal("waits for #314, which did not finish", r.Text);
    }

    [Fact]
    public void A_park_of_the_old_per_run_decision_limit_is_held_by_the_pool_until_the_next_run_puts_it_back()
    {
        var r = PoolWaiting.Classify("7", "parked", Parked("The master already made 100 decisions in this run."), null, null, true);
        Assert.Equal(PoolWaitGroup.Pool, r.Group);
        Assert.Equal(PoolWaitCodes.DecisionLimit, r.Code);
        Assert.Contains("next pool run puts it back", r.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_queued_task_the_decision_window_holds_waits_for_the_pool_not_for_you()
    {
        // Task 747: the run holds it in the queue with this slot text.
        var text = PoolDecisionLimit.Text(new PoolMasterConfig(), new DateTimeOffset(2026, 12, 5, 14, 5, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
        var slot = new PoolSlot("7", "waiting", text, DateTimeOffset.UnixEpoch);
        var held = PoolWaiting.Classify("7", "ready", null, slot, null, true);
        Assert.Equal(PoolWaitGroup.Pool, held.Group);
        Assert.Equal(PoolWaitCodes.DecisionLimit, held.Code);
        Assert.Equal("waits for the pool master's decision window: its limit of 100 decisions in 6 h is reached; it answers again after 14:05", held.Text);

        // Between runs: a question the master answers waits for the window while it is full.
        var question = PoolWaiting.Classify("8", "needs an answer", null, null, null, true, decisionWindow: text);
        Assert.Equal(PoolWaitGroup.Pool, question.Group);
        Assert.Equal(PoolWaitCodes.DecisionLimit, question.Code);
        Assert.Equal(PoolWaitGroup.Slot, PoolWaiting.Classify("8", "needs an answer", null, null, null, true).Group);
        Assert.Equal(PoolWaitGroup.You, PoolWaiting.Classify("8", "needs an answer", null, null, null, false, decisionWindow: text).Group);
    }

    [Fact]
    public void The_decision_window_is_a_sliding_window_and_a_reserved_place_counts_until_it_is_used()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 8, 0, 0, TimeSpan.Zero));
        var limit = new PoolDecisionLimit(() => new PoolMasterConfig { MaxDecisions = 2, DecisionWindowHours = 6 }, null, clock);

        Assert.True(limit.TryReserve());
        limit.Made("1");
        clock.Advance(TimeSpan.FromHours(1));
        Assert.True(limit.TryReserve());
        Assert.False(limit.TryReserve());
        limit.Unused();
        Assert.True(limit.TryReserve());
        limit.Made("2");
        Assert.False(limit.HasRoom());
        Assert.Equal(new DateTimeOffset(2026, 12, 5, 14, 0, 0, TimeSpan.Zero), limit.FreeAt());

        clock.Advance(TimeSpan.FromHours(5));
        Assert.True(limit.HasRoom());
        Assert.Null(limit.FreeAt());
    }

    /// <summary>A fake clock that moves by <see cref="Step"/> right after each look at it.</summary>
    private sealed class MovingClock(DateTimeOffset start) : Microsoft.Extensions.Time.Testing.FakeTimeProvider(start)
    {
        public TimeSpan Step { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            var now = base.GetUtcNow();
            Advance(Step);
            return now;
        }
    }

    [Fact]
    public void Whether_a_run_may_wait_for_the_window_is_answered_with_one_look_at_the_clock()
    {
        // The oldest decision leaves the window between two looks. Asked as HasRoom() then FreeAt(), the first look
        // says full and the second says there is nothing to wait for: the run ended with the held task still queued.
        var clock = new MovingClock(new DateTimeOffset(2026, 12, 5, 8, 0, 0, TimeSpan.Zero));
        var limit = new PoolDecisionLimit(() => new PoolMasterConfig { MaxDecisions = 1, DecisionWindowHours = 6 }, null, clock);
        Assert.True(limit.TryReserve());
        limit.Made("1");

        clock.Step = TimeSpan.FromHours(6) + TimeSpan.FromMinutes(1);
        Assert.False(limit.HasRoom() || limit.FreeAt() is not null);

        clock.Step = TimeSpan.Zero;
        Assert.True(limit.TryReserve());
        limit.Made("2");
        clock.Step = TimeSpan.FromHours(6) + TimeSpan.FromMinutes(1);
        Assert.True(limit.HasRoomBy(null));
    }

    [Fact]
    public void A_triage_running_elsewhere_is_held_by_the_pool()
    {
        var r = PoolWaiting.Classify("7", "parked", Parked("Waiting: the triage of this task is running in cli (process 12) and no stored result exists yet."), null, null, false);
        Assert.Equal(PoolWaitGroup.Pool, r.Group);
        Assert.Equal(PoolWaitCodes.TriageElsewhere, r.Code);
    }

    [Fact]
    public void An_unknown_park_reason_waits_for_you()
    {
        var r = PoolWaiting.Classify("7", "parked", Parked("Something new."), null, null, false);
        Assert.Equal(PoolWaitGroup.You, r.Group);
        Assert.Equal(PoolWaitCodes.Parked, r.Code);
    }

    [Fact]
    public void A_queue_task_that_waits_for_a_dependency_names_it()
    {
        var r = PoolWaiting.Classify("7", "waits for 519", null, null, null, false);
        Assert.Equal(PoolWaitGroup.OtherTask, r.Group);
        Assert.Equal(PoolWaitCodes.DependsOn, r.Code);
        Assert.Equal("519", r.WaitsFor);
        Assert.Equal("waits for #519", r.Text);
    }

    [Fact]
    public void A_slot_held_for_a_dependency_waits_for_that_task()
    {
        var r = PoolWaiting.Classify("7", "ready", null, Waiting("waits for task 520 (depends-on)"), null, false);
        Assert.Equal(PoolWaitGroup.OtherTask, r.Group);
        Assert.Equal("520", r.WaitsFor);
    }

    [Fact]
    public void A_slot_that_shares_a_hot_file_waits_for_files_and_names_the_task()
    {
        var r = PoolWaiting.Classify("7", "ready", null, Waiting("shares files with task 340 (hot file src/Workspace/Migrations)"), null, false);
        Assert.Equal(PoolWaitGroup.Slot, r.Group);
        Assert.Equal(PoolWaitCodes.HotFile, r.Code);
        Assert.Equal("340", r.WaitsFor);
        Assert.Equal("shares files with #340 (hot file src/Workspace/Migrations)", r.Text);
    }

    [Fact]
    public void Busy_slots_and_ready_tasks_wait_for_a_slot()
    {
        Assert.Equal(PoolWaitCodes.SlotBusy, PoolWaiting.Classify("7", "ready", null, Waiting("all 4 slot(s) are busy"), null, false).Code);
        var ready = PoolWaiting.Classify("7", "ready", null, null, null, false);
        Assert.Equal(PoolWaitGroup.Slot, ready.Group);
        Assert.Equal(PoolWaitCodes.Queued, ready.Code);
        Assert.Equal(PoolWaitGroup.Slot, PoolWaiting.Classify("7", "not triaged", null, null, null, false).Group);
    }

    [Fact]
    public void A_triage_question_waits_for_you_unless_the_master_answers_it()
    {
        Assert.Equal(PoolWaitGroup.You, PoolWaiting.Classify("7", "needs an answer", null, null, null, false).Group);
        var master = PoolWaiting.Classify("7", "needs an answer", null, null, null, true);
        Assert.Equal(PoolWaitGroup.Slot, master.Group);
        Assert.Equal(PoolWaitCodes.MasterAnswers, master.Code);
    }

    [Fact]
    public void A_pause_holds_the_tasks_that_would_start_but_not_those_that_wait_for_you()
    {
        var pause = new PoolPause("usage limit", At.AddHours(2), At);
        Assert.Equal(PoolWaitGroup.Pool, PoolWaiting.Classify("7", "ready", null, null, pause, false).Group);
        Assert.Equal(PoolWaitCodes.Paused, PoolWaiting.Classify("7", "ready", null, Waiting("all 4 slot(s) are busy"), pause, false).Code);
        Assert.Equal(PoolWaitGroup.You, PoolWaiting.Classify("7", "parked", Parked("x", "secrets"), null, pause, false).Group);
        Assert.Equal(PoolWaitGroup.OtherTask, PoolWaiting.Classify("7", "waits for 3", null, null, pause, false).Group);
    }

    [Fact]
    public void Counts_add_up_per_group()
    {
        var list = new[]
        {
            PoolWaiting.Classify("1", "parked", Parked("x", "secrets"), null, null, false),
            PoolWaiting.Classify("2", "waits for 1", null, null, null, false),
            PoolWaiting.Classify("3", "waits for 1", null, null, null, false),
            PoolWaiting.Classify("4", "ready", null, null, null, false),
            PoolWaiting.Classify("5", "parked", Parked("The master already made 100 decisions in this run."), null, null, false),
        };
        var counts = PoolWaiting.Count(list);
        Assert.Equal(new PoolWaitCounts(1, 2, 1, 1), counts);
    }
}
