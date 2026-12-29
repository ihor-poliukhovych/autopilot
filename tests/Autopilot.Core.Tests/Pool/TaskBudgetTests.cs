using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Task 748: a total budget per task and a final outcome without a person.</summary>
public sealed class TaskBudgetTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeMaster _master = new();
    private readonly FakeTasks _tasks = new();

    // Three retries, so the budget of three runs ends the task before its retries do.
    private PoolConfig _config = new()
    {
        Unattended = true,
        OnFailure = new PoolFailureConfig { Retries = 3 },
        Budget = new PoolBudgetConfig { TaskRuns = 3, TaskHours = null },
    };

    public TaskBudgetTests()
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

    private static ImplementResult Failed(string id) => new(id, ImplementOutcome.Failed, "Tests failed: Foo.Bar expected 1, got 2.", "autopilot/" + id);

    private static ImplementResult Done(string id) => new(id, ImplementOutcome.Published, "ok", "autopilot/" + id);

    private Task<PoolRunResult> RunAsync(Func<string, ImplementResult> implement, List<string> implemented) =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            (id, _) =>
            {
                lock (implemented) { implemented.Add(id); }
                return Task.FromResult(implement(id));
            },
            new PoolRunOptions
            {
                Config = () => _config,
                Master = _master,
                Tasks = _tasks,
                State = _state,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
                Wait = (_, _) => Task.CompletedTask,
                Jitter = () => 0,
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None).NotCrashedAsync();

    private PoolDecisionLimit Limit() => new(() => _config.Master, _state, _clock);

    private PoolParkedRecheck Recheck() => new(_state, _pool, _tasks, () => _config, _clock, _master);

    private void CountRuns(string id, int runs)
    {
        for (var i = 0; i < runs; i++)
        {
            _state.CountAgentRun(id, i == 0 ? "implement" : "retry", _clock.GetUtcNow().AddMinutes(-60 + i));
        }
    }

    private bool InPool(string id) => _pool.List().Any(e => e.WorkItemId == id);

    [Fact]
    public async Task A_task_that_waits_for_a_person_is_not_put_to_the_master_at_the_end_of_its_budget()
    {
        var tasks = new FakeTasks { SecurityHold = "Needs a person: held." };
        _master.BudgetEnd = _ => new BudgetEndAnswer(BudgetOutcomes.Split, "Split it.", Subtasks: [new BudgetSubtask("One", "Text"), new BudgetSubtask("Two", "Text")]);
        _pool.Add("1");

        var result = await new TaskBudgetEnd(_state, _pool, tasks, _master, () => _config, _clock)
            .DecideAsync("1", TaskBudget.Of(_state, _config.Budget, "1", _clock.GetUtcNow()), null, _ => true, (_, _) => { }, CancellationToken.None);

        Assert.Equal(BudgetOutcomes.Person, result.Outcome);
        Assert.Empty(_master.BudgetAsked);
        Assert.Empty(tasks.Subtasks);
        Assert.False(InPool("1"));
        Assert.Contains("Needs a person: held.", Assert.Single(_state.Parked()).Reason, StringComparison.Ordinal);
    }

    private Task<BudgetEndResult> EndBudgetAsync(string id) => new TaskBudgetEnd(_state, _pool, _tasks, _master, () => _config, _clock)
        .DecideAsync(id, TaskBudget.Of(_state, _config.Budget, id, _clock.GetUtcNow()), null, _ => true, (_, _) => { }, CancellationToken.None);

    [Fact]
    public async Task After_the_answer_of_a_person_a_held_task_is_put_to_the_master_once()
    {
        CountRuns("1", 3);
        _tasks.SecurityHold = "Needs a person: held.";
        _pool.Add("1");
        await EndBudgetAsync("1");

        _tasks.SecurityHold = null;
        _state.Unpark("1");
        _pool.Add("1");
        var result = await EndBudgetAsync("1");

        Assert.Single(_master.BudgetAsked);
        Assert.DoesNotContain("already chose", result.Message, StringComparison.Ordinal);
        Assert.Single(_state.Decisions(), d => d.Kind == DecisionKinds.BudgetEnd);
        Assert.True(TaskBudget.Of(_state, _config.Budget, "1", _clock.GetUtcNow()).UsedUp);
    }

    [Fact]
    public async Task A_held_task_that_comes_back_without_an_answer_is_parked_again_and_nothing_piles_up()
    {
        CountRuns("1", 3);
        _tasks.SecurityHold = "Needs a person: held.";
        _pool.Add("1");
        await EndBudgetAsync("1");
        _state.Unpark("1");
        _pool.Add("1");

        var result = await EndBudgetAsync("1");

        Assert.Contains("Needs a person: held.", result.Message, StringComparison.Ordinal);
        var parked = Assert.Single(_state.Parked());
        Assert.Contains("Needs a person: held.", parked.Reason, StringComparison.Ordinal);
        Assert.Equal(ParkCodes.Name(ParkCode.Budget), parked.Code);
        Assert.False(InPool("1"));
        Assert.Empty(_master.BudgetAsked);
        Assert.Empty(_state.Decisions());
    }

    [Fact]
    public async Task A_run_of_the_pool_after_the_answer_asks_the_master_about_a_task_it_had_held()
    {
        _tasks.SecurityHold = "Needs a person: held.";
        _pool.Add("1");
        var implemented = new List<string>();
        await RunAsync(Failed, implemented);
        Assert.Empty(_master.BudgetAsked);
        Assert.Contains("Needs a person: held.", Assert.Single(_state.Parked()).Reason, StringComparison.Ordinal);
        var runs = implemented.Count;

        // What 'task answer' does: the task is unparked and back in the pool.
        _tasks.SecurityHold = null;
        _state.Unpark("1");
        _pool.Add("1");
        await RunAsync(Failed, implemented);

        Assert.Single(_master.BudgetAsked);
        Assert.Equal(runs, implemented.Count);
        Assert.DoesNotContain("already chose", Assert.Single(_state.Parked()).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_held_task_the_master_had_no_room_for_does_not_end_the_re_check_of_the_others()
    {
        _config = _config with { Master = new PoolMasterConfig { AnswerHumanQuestions = true } };
        _tasks.SecurityHold = "Needs a person: held.";
        foreach (var id in new[] { "1", "2" })
        {
            CountRuns(id, 3);
            _state.Park(id, null, "The master chooses later.", _clock.GetUtcNow(), ParkCode.BudgetPending);
        }

        await Recheck().RunAsync((_, _) => true, (_, _) => null, Limit(), CancellationToken.None);

        Assert.All(_state.Parked(), p => Assert.Equal(ParkCodes.Name(ParkCode.Budget), p.Code));
    }

    // ---------- the acceptance test ----------

    [Fact]
    public async Task A_task_with_a_budget_of_three_runs_fails_three_times_gets_one_final_master_call_and_undo_gives_a_fresh_budget()
    {
        _pool.Add("1");
        var implemented = new List<string>();

        await RunAsync(Failed, implemented);

        Assert.Equal(3, implemented.Count);
        Assert.Single(_master.BudgetAsked);
        Assert.Contains("3 of 3 runs", _master.BudgetAsked[0].Budget, StringComparison.Ordinal);
        var decision = Assert.Single(_state.Decisions(), d => d.Kind == DecisionKinds.BudgetEnd);
        Assert.Equal("Left to a person.", decision.Answer);
        var parked = Assert.Single(_state.Parked());
        Assert.Equal(ParkCodes.Name(ParkCode.Budget), parked.Code);
        Assert.False(InPool("1"));
        Assert.Contains("used up", parked.Reason, StringComparison.Ordinal);
        Assert.True(TaskBudget.Of(_state, _config.Budget, "1", _clock.GetUtcNow()).UsedUp);

        // It does not enter the pool again: the re-check leaves it, and a run that finds it in the queue does not implement it.
        _config = _config with { Master = new PoolMasterConfig { AnswerHumanQuestions = true } };
        Assert.Empty(await Recheck().RunAsync((_, _) => true, (_, _) => null, Limit(), CancellationToken.None));
        Assert.False(InPool("1"));
        _pool.Add("1");
        implemented.Clear();
        await RunAsync(Failed, implemented);
        Assert.Empty(implemented);
        Assert.Single(_master.BudgetAsked); // the master chose once; the second time goes to a person without a master run

        // Undo puts it back in the pool with a fresh budget.
        var first = _state.Decisions().Last(d => d.Kind == DecisionKinds.BudgetEnd);
        Assert.True(SelfAnsweredAudit.Undo(_state, _pool, null, first.Id, "person", _clock.GetUtcNow()));
        Assert.True(InPool("1"));
        Assert.Empty(_state.Parked());
        Assert.Equal(0, TaskBudget.Of(_state, _config.Budget, "1", _clock.GetUtcNow()).Runs);
        Assert.NotNull(_state.Decision(first.Id)!.RevertedAt);

        _clock.Advance(TimeSpan.FromMinutes(1));
        implemented.Clear();
        await RunAsync(Done, implemented);
        Assert.Equal(["1"], implemented);
    }

    // ---------- the re-check ----------

    [Fact]
    public async Task The_recheck_does_not_put_back_a_used_up_task_and_asks_the_master_for_its_final_outcome_instead()
    {
        _config = _config with { Master = new PoolMasterConfig { AnswerHumanQuestions = true } };
        CountRuns("2", 3);
        // An infrastructure park the re-check would put back at once.
        _state.Park("2", null, "Unable to create 'x/.git/index.lock': File exists.", _clock.GetUtcNow().AddHours(-2), ParkCode.TransientLock);
        _master.BudgetEnd = _ => new BudgetEndAnswer(BudgetOutcomes.Close, "The behaviour already exists in the search command since task 12.");

        var made = await Recheck().RunAsync((_, _) => true, (_, _) => null, Limit(), CancellationToken.None);

        var decision = Assert.Single(made);
        Assert.Equal(DecisionKinds.BudgetEnd, decision.Kind);
        Assert.Equal("Closed as won't-do.", decision.Answer);
        Assert.Equal(["2"], _tasks.Closed);
        Assert.Contains("2", _tasks.LeftoversAsked); // the work branch is cleaned up
        Assert.Empty(_state.Parked());
        Assert.False(InPool("2"));
    }

    [Fact]
    public async Task At_the_decision_limit_a_used_up_task_waits_parked_and_the_next_recheck_decides()
    {
        _config = _config with { Master = new PoolMasterConfig { AnswerHumanQuestions = true, MaxDecisions = 1 } };
        CountRuns("3", 3);
        _state.Park("3", null, "It failed 3 time(s) and the retries are used up: boom", _clock.GetUtcNow().AddHours(-1), ParkCode.RetriesUsedUp);
        var full = Limit();
        Assert.True(full.TryReserve());
        full.Made("other");

        Assert.Empty(await Recheck().RunAsync((_, _) => true, (_, _) => null, full, CancellationToken.None));
        Assert.Equal(ParkCodes.Name(ParkCode.BudgetPending), Assert.Single(_state.Parked()).Code);
        Assert.Empty(_master.BudgetAsked);

        _clock.Advance(TimeSpan.FromHours(7));
        var made = await Recheck().RunAsync((_, _) => true, (_, _) => null, Limit(), CancellationToken.None);
        Assert.Single(made);
        Assert.Single(_master.BudgetAsked);
        Assert.Equal(ParkCodes.Name(ParkCode.Budget), Assert.Single(_state.Parked()).Code);
    }

    // ---------- outcomes ----------

    [Fact]
    public async Task A_split_puts_the_subtasks_in_the_pool_and_undo_takes_them_out_again()
    {
        _pool.Add("4");
        _master.BudgetEnd = _ => new BudgetEndAnswer(BudgetOutcomes.Split, "The task mixes the parser and the command line, which fail separately.",
            Subtasks: [new BudgetSubtask("Parse the new syntax", "Add the parser for the new syntax with tests for each form."), new BudgetSubtask("Wire the command", "Call the new parser from the command line and cover it with a test.")]);

        await RunAsync(Failed, []);

        Assert.Equal(2, _tasks.Subtasks.Count);
        // The subtasks failed too: each was left to a person when its own budget was used up, never split again.
        var parked = _state.Parked().ToDictionary(p => p.WorkItemId);
        Assert.Equal(ParkCodes.Name(ParkCode.BudgetSplit), parked["4"].Code);
        Assert.Equal(ParkCodes.Name(ParkCode.Budget), parked["s1"].Code);
        Assert.Contains("itself a subtask of a split", parked["s1"].Reason, StringComparison.Ordinal);
        var decision = Assert.Single(_state.Decisions(), d => d.Kind == DecisionKinds.BudgetEnd && d.WorkItemId == "4");
        Assert.Equal("Split into #s1, #s2.", decision.Answer);
        Assert.Equal(3, _master.BudgetAsked.Count);

        _pool.Add("s1");
        Assert.True(SelfAnsweredAudit.Undo(_state, _pool, null, decision.Id, "person", _clock.GetUtcNow()));
        Assert.False(InPool("s1"));
        Assert.True(InPool("4"));
    }

    [Fact]
    public async Task A_rewrite_changes_the_task_text_and_gives_it_a_fresh_budget_in_the_pool()
    {
        _pool.Add("5");
        _master.BudgetEnd = _ => new BudgetEndAnswer(BudgetOutcomes.Rewrite, "The text asks for three features; only the first is needed now.",
            "Add the export button", "Add an Export button to the report page that downloads the table as CSV. Nothing else.");

        await RunAsync(Failed, []);

        Assert.Equal("Add the export button", _tasks.Infos["5"].Title);
        Assert.True(InPool("5"));
        Assert.Empty(_state.Parked());
        Assert.Equal(0, TaskBudget.Of(_state, _config.Budget, "5", _clock.GetUtcNow().AddMinutes(1)).Runs);
        Assert.Equal(0, _state.Failures("5"));
        var undo = _state.BudgetEndUndoOf(Assert.Single(_state.Decisions(), d => d.Kind == DecisionKinds.BudgetEnd).Id);
        Assert.Equal("Body of 5", undo!.Body); // the old text is kept for undo
    }

    [Fact]
    public async Task An_answer_code_refuses_leaves_the_task_to_a_person()
    {
        _pool.Add("6");
        _master.BudgetEnd = _ => new BudgetEndAnswer(BudgetOutcomes.Split, "Too big for one go, so it is split into parts.",
            Subtasks: [new BudgetSubtask("Only one part", "A single subtask is not a split of the task at all.")]);

        await RunAsync(Failed, []);

        var parked = Assert.Single(_state.Parked());
        Assert.Equal(ParkCodes.Name(ParkCode.Budget), parked.Code);
        Assert.Contains("1 subtask(s)", parked.Reason, StringComparison.Ordinal);
        Assert.Empty(_tasks.Subtasks);
    }

    [Fact]
    public void The_time_a_gate_waited_for_another_task_does_not_count_against_the_hours()
    {
        // Task 762: its gate started at 11:02 but waited until 11:29 for the gate of task 779, and that counted as its own time.
        var budget = new PoolBudgetConfig { TaskRuns = null, TaskHours = 24 };
        var now = _clock.GetUtcNow();
        _state.CountAgentRun("762", "implement", now.AddHours(-24).AddMinutes(-10));

        Assert.True(TaskBudget.Of(_state, budget, "762", now).HoursUsedUp);

        _state.AddTaskWait("762", now.AddHours(-2), TimeSpan.FromMinutes(27));

        var use = TaskBudget.Of(_state, budget, "762", now);
        Assert.Equal(TimeSpan.FromMinutes(27), use.Waited);
        Assert.False(use.HoursUsedUp);
        Assert.Equal("active 23.7 of 24 h (wall 24.1 h)", use.Text);
        Assert.False(TaskBudget.All(_state, budget, now)["762"].UsedUp);
        // The clock goes on: 18 minutes later the task's own time is 24 hours and one minute.
        Assert.True(TaskBudget.Of(_state, budget, "762", now.AddMinutes(18)).HoursUsedUp);
    }

    [Fact]
    public void A_wait_of_another_task_or_from_before_a_fresh_budget_is_not_taken_off()
    {
        var budget = new PoolBudgetConfig { TaskRuns = null, TaskHours = 24 };
        var now = _clock.GetUtcNow();
        _state.AddTaskWait("7", now.AddHours(-30), TimeSpan.FromHours(3));
        _state.AddTaskWait("8", now.AddHours(-2), TimeSpan.FromHours(3));
        _state.AddTaskWait("7", now.AddHours(-1), TimeSpan.Zero);
        _state.ResetTaskBudget("7", now.AddHours(-26));
        _state.CountAgentRun("7", "implement", now.AddHours(-25));

        var use = TaskBudget.Of(_state, budget, "7", now);

        Assert.Equal(TimeSpan.Zero, use.Waited);
        Assert.True(use.HoursUsedUp);
    }

    [Fact]
    public async Task The_hours_budget_ends_a_task_whose_first_run_is_too_long_ago()
    {
        _config = _config with { Budget = new PoolBudgetConfig { TaskRuns = null, TaskHours = 24 } };
        _state.CountAgentRun("7", "implement", _clock.GetUtcNow().AddHours(-25));
        _pool.Add("7");
        var implemented = new List<string>();

        await RunAsync(Done, implemented);

        Assert.Empty(implemented);
        Assert.Single(_master.BudgetAsked);
        Assert.Contains("active 24 of 24 h (wall 25 h)", _master.BudgetAsked[0].Budget, StringComparison.Ordinal);
    }

    // ---------- only active time counts (task 817) ----------

    private static readonly PoolBudgetConfig Day = new() { TaskRuns = null, TaskHours = 24 };

    private void Step(string id, DateTimeOffset from, TimeSpan took)
    {
        var steps = new AgentRunStore(_workspace, "demo");
        var step = steps.Start(id, AgentRunRoles.Builder, null, null, null, from);
        steps.Finish(step, from + took, true, TokenUsage.Zero, null, null, null);
    }

    [Fact]
    public void A_task_with_one_short_run_parked_for_30_hours_and_queued_again_is_not_used_up()
    {
        var start = _clock.GetUtcNow();
        _state.CountAgentRun("665", "implement", start);
        _state.Park("665", null, "A question for a person.", start.AddMinutes(15));
        _state.RemoveParked("665");
        _state.StartTaskIdle("665", TaskWaitKinds.Queued, start.AddHours(30));
        var now = start.AddHours(31);

        var use = TaskBudget.Of(_state, Day, "665", now);

        Assert.False(use.HoursUsedUp);
        Assert.False(use.UsedUp);
        Assert.Equal("active 0.2 of 24 h (wall 31 h)", use.Text);
        _state.EndTaskIdle("665", now);
        Assert.Equal([TaskWaitKinds.Parked, TaskWaitKinds.Queued], _state.TaskWaits("665").Select(w => w.Kind));
        Assert.Equal(use.Text, TaskBudget.All(_state, Day, now)["665"].Text);
    }

    [Fact]
    public void Runs_that_together_take_more_than_24_active_hours_use_up_the_hours()
    {
        var start = _clock.GetUtcNow();
        _state.CountAgentRun("9", "implement", start);
        Step("9", start, TimeSpan.FromHours(13));
        Step("9", start.AddHours(40), TimeSpan.FromHours(12));
        _state.AddTaskWait("9", start.AddHours(13), TimeSpan.FromHours(27), TaskWaitKinds.Parked);

        Assert.True(TaskBudget.Of(_state, Day, "9", start.AddHours(52)).HoursUsedUp);
    }

    [Theory]
    [InlineData(TaskWaitKinds.Queued)]
    [InlineData(TaskWaitKinds.UsageLimit)]
    public void Time_queued_or_paused_for_the_usage_limit_does_not_count(string kind)
    {
        var start = _clock.GetUtcNow();
        _state.CountAgentRun("10", "implement", start);
        _state.StartTaskIdle("10", kind, start.AddHours(1));
        _state.EndTaskIdle("10", start.AddHours(30));

        var use = TaskBudget.Of(_state, Day, "10", start.AddHours(31));

        Assert.Equal(TimeSpan.FromHours(2), use.Used);
        Assert.False(use.UsedUp);
        Assert.Equal(kind, Assert.Single(_state.TaskWaits("10")).Kind);
    }

    [Fact]
    public void A_wait_stored_without_a_kind_is_read_as_a_gate_wait()
    {
        using (var connection = _workspace.Open())
        {
            using var command = connection.CreateCommand();
            // The table as an older build made it, in a workspace from before migration 039 (no "kind" column); the open adds the column.
            command.CommandText = "DROP TABLE pool_task_waits; DELETE FROM schema_version WHERE version > 38;"
                + "CREATE TABLE pool_task_waits (project_key TEXT NOT NULL, work_item_id TEXT NOT NULL, started_at TEXT NOT NULL, seconds INTEGER NOT NULL);"
                + "INSERT INTO pool_task_waits VALUES ('demo', '11', '2026-12-05T08:00:00.0000000+00:00', 60);";
            command.ExecuteNonQuery();
        }

        Assert.Equal(TaskWaitKinds.Gate, Assert.Single(_state.TaskWaits("11")).Kind);
    }

    [Fact]
    public async Task The_pool_records_the_time_a_task_was_parked_when_it_runs_again()
    {
        _config = _config with { Budget = Day };
        var now = _clock.GetUtcNow();
        _state.CountAgentRun("12", "implement", now.AddHours(-31));
        _state.Park("12", null, "A question for a person.", now.AddHours(-30));
        _state.RemoveParked("12");
        _pool.Add("12");
        var implemented = new List<string>();

        await RunAsync(Done, implemented);

        Assert.Equal(["12"], implemented);
        Assert.Empty(_master.BudgetAsked);
        Assert.Contains(_state.TaskWaits("12"), w => w.Kind == TaskWaitKinds.Parked && w.Waited == TimeSpan.FromHours(30));
    }

    [Theory]
    [InlineData(ParkCode.Budget)]
    [InlineData(ParkCode.BudgetPending)]
    public async Task The_recheck_puts_back_an_hours_only_budget_end_whose_active_time_is_under_the_cap(ParkCode code)
    {
        _config = _config with { Budget = Day, Master = new PoolMasterConfig { AnswerHumanQuestions = true } };
        var now = _clock.GetUtcNow();
        // Parked by the old rule: no waits were recorded, only the run's own step.
        _state.CountAgentRun("13", "implement", now.AddHours(-96));
        Step("13", now.AddHours(-96), TimeSpan.FromMinutes(15));
        _state.Park("13", null, "The task's budget is used up (1 of 8 runs, 24 of 24 hours): its time. Left to a person.", now.AddHours(-2), code);
        // Really over its hours: it stays.
        _state.CountAgentRun("14", "implement", now.AddHours(-26));
        Step("14", now.AddHours(-26), TimeSpan.FromHours(25));
        _state.Park("14", null, "The task's budget is used up (1 of 8 runs, 24 of 24 hours): its time.", now.AddHours(-1), ParkCode.Budget);

        var made = await Recheck().RunAsync((_, _) => false, (_, _) => null, Limit(), CancellationToken.None);

        Assert.Equal(PoolParkedRecheck.UnderBudgetAnswer, Assert.Single(made, d => d.WorkItemId == "13").Answer);
        Assert.True(InPool("13"));
        Assert.False(InPool("14"));
        Assert.Equal("14", Assert.Single(_state.Parked()).WorkItemId);
        Assert.Empty(_master.BudgetAsked);
    }

    // ---------- the guard ----------

    public static TheoryData<BudgetEndAnswer, string> Refused() => new()
    {
        { new BudgetEndAnswer("retry", "Just try once more, it may work this time."), BudgetOutcomes.Person },
        { new BudgetEndAnswer(BudgetOutcomes.Close, "no"), BudgetOutcomes.Person },
        { new BudgetEndAnswer(BudgetOutcomes.Rewrite, "Simpler text helps the agent finish it.", null, "Body"), BudgetOutcomes.Person },
        { new BudgetEndAnswer(BudgetOutcomes.Rewrite, "Simpler text helps the agent finish it.", null, "Same body, the text of the task as it is today."), BudgetOutcomes.Person },
        { new BudgetEndAnswer(BudgetOutcomes.Split, "Two parts that fail separately in the runs.", Subtasks: [new BudgetSubtask("A", "x"), new BudgetSubtask("B", "y")]), BudgetOutcomes.Person },
        { new BudgetEndAnswer(BudgetOutcomes.Close, "The command exists already since task 12 merged.", Failure: "timeout"), BudgetOutcomes.Person },
        { new BudgetEndAnswer(BudgetOutcomes.Close, "The command exists already since task 12 merged."), BudgetOutcomes.Close },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void Code_checks_the_masters_final_outcome(BudgetEndAnswer answer, string expected)
    {
        var task = new PoolTaskInfo("Task", "Same body, the text of the task as it is today.", [], []);
        Assert.Equal(expected, BudgetEndGuard.Check(answer, task, PoolCategories.All).Kind);
    }

    // ---------- settings and use ----------

    [Fact]
    public void The_budget_defaults_to_eight_runs_and_twenty_four_hours_and_is_checked()
    {
        var budget = new PoolBudgetConfig();
        Assert.Equal(8, budget.TaskRuns);
        Assert.Equal(24, budget.TaskHours);
        var config = ConfigLoader.Parse("""{ "pool": { "budget": { "taskRuns": 5, "taskHours": null } } }""");
        Assert.Equal(5, config.Pool.Budget.TaskRuns);
        Assert.Null(config.Pool.Budget.TaskHours);
        Assert.Contains(ConfigLoader.Validate(config with { Pool = config.Pool with { Budget = new PoolBudgetConfig { TaskRuns = 0 } } }), p => p.Contains("taskRuns", StringComparison.Ordinal));
        Assert.Contains(ConfigLoader.Validate(config with { Pool = config.Pool with { Budget = new PoolBudgetConfig { TaskHours = 0 } } }), p => p.Contains("taskHours", StringComparison.Ordinal));
    }

    [Fact]
    public void Only_work_runs_count_and_a_reset_starts_a_fresh_budget()
    {
        var now = _clock.GetUtcNow();
        _state.CountAgentRun("8", "triage", now.AddHours(-3));
        _state.CountAgentRun("8", "implement", now.AddHours(-2));
        _state.CountAgentRun("8", "master", now.AddHours(-2));
        _state.CountAgentRun("8", "retry", now.AddHours(-1));

        var use = TaskBudget.Of(_state, new PoolBudgetConfig(), "8", now);
        Assert.Equal(2, use.Runs);
        Assert.Equal(2, use.Hours);
        Assert.Equal("2 of 8 runs, active 2 of 24 h (wall 2 h)", use.Text);
        Assert.Equal("2 of 8 runs, active 2 of 24 h (wall 2 h)", TaskBudget.All(_state, new PoolBudgetConfig(), now)["8"].Text);

        _state.ResetTaskBudget("8", now);
        Assert.Equal(0, TaskBudget.Of(_state, new PoolBudgetConfig(), "8", now).Runs);
        Assert.Equal("0 of 8 runs, 24 hours from the first run", TaskBudget.Of(_state, new PoolBudgetConfig(), "8", now).Text);
    }
}
