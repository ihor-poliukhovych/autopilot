using Autopilot.Core.Config;
using Autopilot.Core.Pool;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>The self-check of Autopilot mode (#431): a timer, deterministic checks, one pool event per check.</summary>
public sealed class PoolSelfCheckTests : IDisposable
{
    private const string Run = "run1";
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly PoolRunEventStore _events;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 11, 28, 1, 0, 0, TimeSpan.Zero));
    private PoolConfig _config = new() { Concurrency = 2, Master = new PoolMasterConfig { AnswerHumanQuestions = true } };
    private readonly PoolSelfCheck _check;

    public PoolSelfCheckTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
        _events = new PoolRunEventStore(_workspace);
        _check = new PoolSelfCheck(_state, _events, _pool, () => _config, _clock);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private IReadOnlyList<PoolRunEventRecord> Checks() => _events.OfKind(PoolRunEvent.SelfCheck);

    /// <summary>The first Tick only starts the timer; this moves to the first due time and runs the check.</summary>
    private SelfCheckResult FirstCheck()
    {
        Assert.Null(_check.Tick(Run));
        _clock.Advance(TimeSpan.FromMinutes(_config.SelfCheckMinutes));
        return _check.Tick(Run)!;
    }

    private SelfCheckResult CheckWithOrphans(int count, int limit)
    {
        IReadOnlyList<Autopilot.Core.Facts.ListedProcess> left =
            [.. Enumerable.Range(1, count).Select(i => new Autopilot.Core.Facts.ListedProcess("dotnet", 100 + i, "/sdk/MSBuild.dll /nodemode:1", 1, null, null, false))];
        var check = new PoolSelfCheck(_state, _events, _pool, () => _config, _clock, orphans: () => left, orphanLimit: limit);
        Assert.Null(check.Tick(Run));
        _clock.Advance(TimeSpan.FromMinutes(_config.SelfCheckMinutes));
        return check.Tick(Run)!;
    }

    [Fact]
    public void More_orphan_dotnet_processes_than_the_limit_warn_and_name_them_and_not_more_does_not()
    {
        var over = CheckWithOrphans(4, 3);
        Assert.Equal(SelfCheckVerdicts.Warning, over.Verdict);
        Assert.Contains("4 dotnet processes have no live parent and no live worktree", over.Reason, StringComparison.Ordinal);
        // The advice never tells the person to end the processes: some may belong to a running gate or agent.
        Assert.DoesNotContain("end them", over.Action, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("by hand", over.Action, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("dotnet 101 (worktree unknown; MSBuild.dll /nodemode:1; parent 1)", over.Reason, StringComparison.Ordinal);

        var atLimit = CheckWithOrphans(3, 3);
        Assert.Equal(SelfCheckVerdicts.Ok, atLimit.Verdict);
        Assert.Null(atLimit.Reason);
    }

    [Fact]
    public void The_setting_defaults_to_20_minutes_and_less_than_5_is_refused()
    {
        Assert.Equal(20, new PoolConfig().SelfCheckMinutes);
        Assert.Equal(30, ConfigLoader.Parse("""{ "pool": { "selfCheckMinutes": 30 } }""").Pool.SelfCheckMinutes);
        Assert.DoesNotContain(ConfigLoader.Validate(ConfigLoader.Parse("""{ "pool": { "selfCheckMinutes": 5 } }""")), p => p.Contains("selfCheckMinutes", StringComparison.Ordinal));
        Assert.Contains(ConfigLoader.Validate(ConfigLoader.Parse("""{ "pool": { "selfCheckMinutes": 4 } }""")),
            p => p.Contains("pool.selfCheckMinutes is 4", StringComparison.Ordinal));
    }

    [Fact]
    public void A_check_runs_once_per_interval_and_not_before()
    {
        _config = _config with { SelfCheckMinutes = 10 };
        Assert.Null(_check.Tick(Run));
        Assert.Equal(_clock.GetUtcNow().AddMinutes(10), _check.NextAt);

        _clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Null(_check.Tick(Run));
        Assert.Empty(Checks());

        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.NotNull(_check.Tick(Run));
        Assert.Single(Checks());

        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Null(_check.Tick(Run));
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.NotNull(_check.Tick(Run));
        Assert.Equal(2, Checks().Count);
    }

    [Fact]
    public void With_autopilot_mode_off_nothing_runs_and_no_event_is_written()
    {
        _config = new PoolConfig();
        for (var i = 0; i < 5; i++)
        {
            Assert.Null(_check.Tick(Run));
            _clock.Advance(TimeSpan.FromMinutes(30));
        }

        Assert.Empty(Checks());
        Assert.Null(_check.NextAt);
    }

    [Fact]
    public void The_workspace_switch_starts_the_timer_and_wins_over_the_old_project_key()
    {
        _config = new PoolConfig();
        new Autopilot.Core.Workspace.WorkspaceSettings(_workspace).SetAutopilotMode(true);

        Assert.NotNull(FirstCheck());
        Assert.Single(Checks());

        _config = _config with { Master = new PoolMasterConfig { AnswerHumanQuestions = true } };
        new Autopilot.Core.Workspace.WorkspaceSettings(_workspace).SetAutopilotMode(false);
        _clock.Advance(TimeSpan.FromMinutes(20));
        Assert.Null(_check.Tick(Run));
        Assert.Single(Checks());
    }

    [Fact]
    public void A_quiet_pool_with_an_empty_queue_is_ok_and_the_event_holds_the_facts()
    {
        _config = _config with { Budget = new PoolBudgetConfig { MaxAgentRuns = 10 } };
        _events.Append(Run, PoolRunEvent.TaskMerged, _clock.GetUtcNow(), "9");

        var result = FirstCheck();

        Assert.Equal(SelfCheckVerdicts.Ok, result.Verdict);
        var line = Assert.Single(Checks()).Detail!;
        Assert.StartsWith("Self-check: ok.", line, StringComparison.Ordinal);
        Assert.Contains("pool running", line, StringComparison.Ordinal);
        Assert.Contains("idle slots 2 of 2 (empty queue)", line, StringComparison.Ordinal);
        Assert.Contains("last merge 20 min ago", line, StringComparison.Ordinal);
        Assert.Contains("failures in a row 0", line, StringComparison.Ordinal);
        Assert.Contains("parked since the last check 0", line, StringComparison.Ordinal);
        Assert.Contains("budget 0 of 10 agent runs in 24 hours", line, StringComparison.Ordinal);
        Assert.Null(result.Action);
    }

    [Fact]
    public void Idle_slots_with_waiting_tasks_say_why()
    {
        _pool.Add("1");
        _pool.Add("2");
        _pool.Add("3");
        _state.SetSlot("1", "running", null, _clock.GetUtcNow());
        _state.SetSlot("2", "waiting", "shares files with task 1 (src/A.cs)", _clock.GetUtcNow());
        _state.SetSlot("3", "waiting", "waits for task 1 (depends-on)", _clock.GetUtcNow());
        _events.Append(Run, PoolRunEvent.TaskMerged, _clock.GetUtcNow(), "9");

        var result = FirstCheck();

        Assert.Contains("idle slots 1 of 2 (file overlap, dependencies; 2 waiting)", result.Line, StringComparison.Ordinal);
        Assert.Equal(SelfCheckVerdicts.Ok, result.Verdict);
    }

    /// <summary>Appends a merge (so "no merge" stays quiet), moves the clock and runs the next check.</summary>
    private SelfCheckResult Later(int minutes)
    {
        _clock.Advance(TimeSpan.FromMinutes(minutes));
        _events.Append(Run, PoolRunEvent.TaskMerged, _clock.GetUtcNow(), "9");
        return _check.Tick(Run)!;
    }

    [Fact]
    public void Idle_slots_held_only_for_expected_reasons_are_a_fact_and_raise_nothing()
    {
        _config = _config with { Concurrency = 4 };
        foreach (var id in new[] { "r1", "r2", "r3" })
        {
            _pool.Add(id);
            _state.SetSlot(id, "running", null, _clock.GetUtcNow());
        }

        for (var i = 1; i <= 38; i++)
        {
            _pool.Add($"w{i}");
            _state.SetSlot($"w{i}", "waiting", i == 1 ? "machine busy: CPU is over 75%" : "waits for task r1 (depends-on)", _clock.GetUtcNow());
        }

        _events.Append(Run, PoolRunEvent.TaskMerged, _clock.GetUtcNow(), "9");
        var result = FirstCheck();

        Assert.Equal(SelfCheckVerdicts.Ok, result.Verdict);
        Assert.Contains("idle slots 1 of 4 (dependencies, machine busy; 38 waiting)", result.Facts);
        Assert.Null(result.Reason);
        Assert.Null(result.Action);
        Assert.Null(result.Target);

        // The other expected reasons never warn either.
        _state.SetSlot("w1", "waiting", "shares files with task r1 (src/A.cs)", _clock.GetUtcNow());
        _state.SetSlot("w2", "waiting", "waits for the pool master's decision limit", _clock.GetUtcNow());
        _state.SetSlot("w3", "waiting", "3 slot(s) are busy", _clock.GetUtcNow());
        _state.SetSlot("w4", "waiting", "starts after the current tasks: the run takes no new tasks (stopping)", _clock.GetUtcNow());
        _state.SetSlot("w5", "waiting", "starts after the current tasks: the run's limit of 5 task(s) is reached", _clock.GetUtcNow());
        Assert.Equal(SelfCheckVerdicts.Ok, Later(20).Verdict);

        // A task held only by the cap on tasks in flight is expected too.
        for (var i = 1; i <= 38; i++)
        {
            _state.SetSlot($"w{i}", "waiting", PoolWaiting.InFlightLimitPrefix + " reached: 2 of 2 (pool.maxTasksInFlight)", _clock.GetUtcNow());
        }

        var capped = Later(20);
        Assert.Equal(SelfCheckVerdicts.Ok, capped.Verdict);
        Assert.Contains(capped.Facts, f => f.Contains("cap on tasks in flight", StringComparison.Ordinal));
        Assert.DoesNotContain(capped.Facts, f => f.Contains("reason not known", StringComparison.Ordinal));
    }

    [Fact]
    public void A_task_without_a_slot_row_warns_only_when_it_was_unseen_at_the_previous_check_too()
    {
        _pool.Add("1");
        _pool.Add("2");
        _pool.Add("3");
        _state.SetSlot("1", "running", null, _clock.GetUtcNow());
        _events.Append(Run, PoolRunEvent.TaskMerged, _clock.GetUtcNow(), "9");

        var first = FirstCheck();
        Assert.Equal(SelfCheckVerdicts.Ok, first.Verdict);
        Assert.Contains("not yet seen by the run", first.Line, StringComparison.Ordinal);

        _state.SetSlot("3", "waiting", "waits for task 1 (depends-on)", _clock.GetUtcNow());
        var second = Later(20);

        Assert.Equal(SelfCheckVerdicts.Warning, second.Verdict);
        Assert.Equal("task:2", second.Target);
        Assert.Contains("task #2 has waited 20 min without the run looking at it", second.Reason, StringComparison.Ordinal);
        Assert.Contains(" Open: task:2.", second.Line, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_reason_and_a_run_that_takes_no_new_tasks_warn_with_a_task_to_open()
    {
        _pool.Add("1");
        _pool.Add("2");
        _state.SetSlot("1", "running", null, _clock.GetUtcNow());
        _state.SetSlot("2", "waiting", "something nobody expected", _clock.GetUtcNow());
        _events.Append(Run, PoolRunEvent.TaskMerged, _clock.GetUtcNow(), "9");

        var unknown = FirstCheck();
        Assert.Equal(SelfCheckVerdicts.Warning, unknown.Verdict);
        Assert.Equal("task:2", unknown.Target);
        Assert.Contains("the run gives no reason why task #2 waits", unknown.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("Pool page", unknown.Action, StringComparison.Ordinal);

        _state.SetSlot("2", "waiting", "the run stopped: it takes no new tasks", _clock.GetUtcNow());
        var stopped = Later(20);
        Assert.Equal(SelfCheckVerdicts.Warning, stopped.Verdict);
        Assert.Equal("task:2", stopped.Target);
        Assert.Contains("the run takes no new tasks though it is not paused or stopping", stopped.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_slot_held_by_machine_busy_for_an_hour_warns_once_per_stretch_and_names_the_limit()
    {
        _config = _config with { SelfCheckMinutes = 61 };
        _pool.Add("1");
        _pool.Add("2");
        _state.SetSlot("1", "running", null, _clock.GetUtcNow());
        _state.SetSlot("2", "waiting", "machine busy: CPU is over 75%", _clock.GetUtcNow());
        _events.Append(Run, PoolRunEvent.TaskMerged, _clock.GetUtcNow(), "9");

        Assert.Null(_check.Tick(Run));
        Assert.Equal(SelfCheckVerdicts.Ok, Later(61).Verdict);
        var warned = Later(61);
        Assert.Equal(SelfCheckVerdicts.Warning, warned.Verdict);
        Assert.Equal("1 of 2 slots has stayed free for 1 h 1 min because CPU is over its 75% limit (pool.resources.maxCpuPercent)", warned.Reason);
        Assert.Equal("settings:pool:maxCpuPercent", warned.Target);

        var again = Later(61);
        Assert.Equal(SelfCheckVerdicts.Ok, again.Verdict);
        Assert.Contains("machine busy 2 h 2 min (CPU over 75%), said at 03:02", again.Facts);

        // A check that sees no hold ends the stretch; a memory stretch warns again after an hour.
        _state.SetSlot("2", "waiting", "waits for task 1 (depends-on)", _clock.GetUtcNow());
        Assert.Equal(SelfCheckVerdicts.Ok, Later(61).Verdict);
        _state.SetSlot("2", "waiting", "machine busy: memory is over 80%", _clock.GetUtcNow());
        Assert.Equal(SelfCheckVerdicts.Ok, Later(61).Verdict);
        var memory = Later(61);
        Assert.Equal(SelfCheckVerdicts.Warning, memory.Verdict);
        Assert.Equal("settings:pool:maxMemoryPercent", memory.Target);
        Assert.Contains("memory is over its 80% limit (pool.resources.maxMemoryPercent)", memory.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_reads_the_target_back_and_a_line_without_one_has_none()
    {
        var at = _clock.GetUtcNow();
        var result = new SelfCheckResult(SelfCheckVerdicts.Warning, ["pool running", "failures in a row 0"], "a reason (pool.resources.maxCpuPercent)", "an action", at, "settings:pool:maxCpuPercent");

        var parsed = PoolSelfCheck.Parse(result.Line, at)!;

        Assert.Equal(result, parsed with { Facts = result.Facts });
        Assert.Equal("settings:pool:maxCpuPercent", parsed.Target);
        Assert.Equal("an action", parsed.Action);

        var old = PoolSelfCheck.Parse("Self-check: warning. pool running. Why: no merge. Action: open the Pipeline page.", at)!;
        Assert.Null(old.Target);
        Assert.Equal("open the Pipeline page", old.Action);
    }

    [Fact]
    public void Idle_slots_with_a_held_task_name_the_known_reason_and_never_say_reason_not_known()
    {
        _pool.Add("1");
        _pool.Add("2");
        _pool.Add("3");
        _state.SetSlot("1", "running", null, _clock.GetUtcNow());
        _state.SetSlot("2", "waiting", "waits for the pool master's decision window: its limit is reached", _clock.GetUtcNow());
        _events.Append(Run, PoolRunEvent.TaskMerged, _clock.GetUtcNow(), "9");

        var result = FirstCheck();

        Assert.Contains("decision limit", result.Line, StringComparison.Ordinal);
        Assert.Contains("not yet seen by the run", result.Line, StringComparison.Ordinal);
        Assert.DoesNotContain("reason not known", result.Line, StringComparison.Ordinal);
    }

    [Fact]
    public void Idle_slots_with_a_machine_busy_task_name_it()
    {
        _pool.Add("1");
        _pool.Add("2");
        _state.SetSlot("1", "running", null, _clock.GetUtcNow());
        _state.SetSlot("2", "waiting", "machine busy: CPU is over 80%", _clock.GetUtcNow());
        _events.Append(Run, PoolRunEvent.TaskMerged, _clock.GetUtcNow(), "9");

        var result = FirstCheck();

        Assert.Contains("machine busy", result.Line, StringComparison.Ordinal);
        Assert.DoesNotContain("reason not known", result.Line, StringComparison.Ordinal);
    }

    [Fact]
    public void No_merge_for_an_hour_while_work_waits_is_a_warning_and_two_hours_a_problem()
    {
        _pool.Add("1");
        _state.SetSlot("1", "running", null, _clock.GetUtcNow());
        _events.Append(Run, PoolRunEvent.TaskMerged, _clock.GetUtcNow(), "9");
        _config = _config with { Concurrency = 1, SelfCheckMinutes = 60 };

        var first = FirstCheck();
        Assert.Equal(SelfCheckVerdicts.Warning, first.Verdict);
        Assert.Contains("last merge 1 h 0 min ago", first.Line, StringComparison.Ordinal);

        _clock.Advance(TimeSpan.FromMinutes(60));
        var second = _check.Tick(Run)!;
        Assert.Equal(SelfCheckVerdicts.Problem, second.Verdict);
        Assert.Contains("no merge for 2 h", second.Reason, StringComparison.Ordinal);
        Assert.NotNull(second.Action);
    }

    [Fact]
    public void Idle_time_before_this_run_does_not_count_as_no_merge()
    {
        // The last merge is 6 hours old, from before this run started: the idle time between runs is not "no merge while tasks run or wait" (#524).
        _pool.Add("1");
        _state.SetSlot("1", "running", null, _clock.GetUtcNow());
        _events.Append("old-run", PoolRunEvent.TaskMerged, _clock.GetUtcNow().AddHours(-6), "9");

        var result = FirstCheck();

        Assert.Equal(SelfCheckVerdicts.Ok, result.Verdict);
        Assert.Contains("last merge 6 h 20 min ago", result.Line, StringComparison.Ordinal);
    }

    [Fact]
    public void No_merge_with_nothing_to_do_is_not_a_problem()
    {
        _config = _config with { SelfCheckMinutes = 180 };

        Assert.Equal(SelfCheckVerdicts.Ok, FirstCheck().Verdict);
    }

    [Fact]
    public void Three_failures_in_a_row_after_a_merge_are_a_problem_and_a_merge_resets_the_count()
    {
        _events.Append(Run, PoolRunEvent.TaskMerged, _clock.GetUtcNow(), "9");
        foreach (var id in new[] { "1", "2", "3" })
        {
            _events.Append(Run, PoolRunEvent.TaskParked, _clock.GetUtcNow(), id, "the gate failed: build");
        }

        var result = FirstCheck();
        Assert.Equal(SelfCheckVerdicts.Problem, result.Verdict);
        Assert.Contains("failures in a row 3", result.Line, StringComparison.Ordinal);
        Assert.Contains("3 tasks failed in a row", result.Reason, StringComparison.Ordinal);

        _events.Append(Run, PoolRunEvent.TaskMerged, _clock.GetUtcNow(), "4");
        _clock.Advance(TimeSpan.FromMinutes(20));
        Assert.Contains("failures in a row 0", _check.Tick(Run)!.Line, StringComparison.Ordinal);
    }

    [Fact]
    public void A_pause_is_a_warning_with_its_reason_and_parked_tasks_since_the_last_check_are_counted()
    {
        _events.Append(Run, PoolRunEvent.TaskMerged, _clock.GetUtcNow(), "9");
        _state.Pause("the agent service is down", null, _clock.GetUtcNow());
        Assert.Null(_check.Tick(Run));
        _clock.Advance(TimeSpan.FromMinutes(5));
        _state.Park("2", null, "needs a look", _clock.GetUtcNow());
        _clock.Advance(TimeSpan.FromMinutes(15));

        var result = _check.Tick(Run)!;

        Assert.Equal(SelfCheckVerdicts.Warning, result.Verdict);
        Assert.Contains("pool paused (the agent service is down)", result.Line, StringComparison.Ordinal);
        Assert.Contains("parked since the last check 1", result.Line, StringComparison.Ordinal);
        Assert.Null(result.Target);
    }

    [Fact]
    public void The_budget_used_up_is_a_problem()
    {
        _events.Append(Run, PoolRunEvent.TaskMerged, _clock.GetUtcNow(), "9");
        _config = _config with { Budget = new PoolBudgetConfig { MaxAgentRuns = 2 } };
        _state.CountAgentRun("1", "implementer", _clock.GetUtcNow());
        _state.CountAgentRun("1", "reviewer", _clock.GetUtcNow());

        var result = FirstCheck();

        Assert.Equal(SelfCheckVerdicts.Problem, result.Verdict);
        Assert.Contains("budget 2 of 2 agent runs in 24 hours", result.Line, StringComparison.Ordinal);
        Assert.Contains("budget", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_check_changes_nothing_but_writes_its_event()
    {
        _pool.Add("1");
        _state.Park("2", PoolCategories.Secrets, "needs a secret", _clock.GetUtcNow());
        foreach (var id in new[] { "3", "4", "5" })
        {
            _events.Append(Run, PoolRunEvent.TaskParked, _clock.GetUtcNow(), id, "same failure");
        }

        Assert.Equal(SelfCheckVerdicts.Problem, FirstCheck().Verdict);

        Assert.Equal(["1"], _pool.List().Select(e => e.WorkItemId));
        Assert.Equal(["2"], _state.Parked().Select(p => p.WorkItemId));
        Assert.Null(_state.CurrentPause());
        Assert.Null(_state.Override());
    }

    [Fact]
    public void The_latest_check_is_read_back_with_its_verdict_reason_and_action()
    {
        Assert.Null(PoolSelfCheck.Latest(_events));
        foreach (var id in new[] { "1", "2", "3" })
        {
            _events.Append(Run, PoolRunEvent.TaskParked, _clock.GetUtcNow(), id, "x");
        }

        var result = FirstCheck();
        var latest = PoolSelfCheck.Latest(_events)!;

        Assert.Equal(result.At, latest.At);
        Assert.Equal(SelfCheckVerdicts.Problem, latest.Verdict);
        Assert.Equal(result.Reason, latest.Reason);
        Assert.Equal(result.Action, latest.Action);
        Assert.Equal(result.Summary, latest.Summary);
    }
}
