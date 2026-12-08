using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>In Autopilot mode the master puts back parked tasks whose cause is gone (task 583).</summary>
public sealed class PoolParkedRecheckTests : IDisposable
{
    private const string WaitingReason = "The task is still not ready after the master's answer. Triage says needs-human: wait for task 1 to merge first.";
    private const string LockReason = "Interrupted: a file or folder of the task is in use by another process (the worktree is locked). It can be tried again.";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeMaster _master = new();
    private readonly FakeTasks _tasks = new();
    private PoolConfig _config = new() { Unattended = true, Master = new PoolMasterConfig { AnswerHumanQuestions = true } };

    public PoolParkedRecheckTests()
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

    private static ImplementResult Done(string id) => new(id, ImplementOutcome.Published, "ok", "autopilot/" + id);

    private Task<PoolRunResult> RunAsync(List<string> implemented) =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            (id, _) =>
            {
                lock (implemented) { implemented.Add(id); }
                return Task.FromResult(Done(id));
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
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

    private PoolParkedRecheck Recheck() => new(_state, _pool, _tasks, () => _config, _clock);

    private Task<IReadOnlyList<PoolDecision>> RecheckAsync(Func<string, DateTimeOffset, bool>? merged = null) =>
        Recheck().RunAsync(merged ?? ((_, _) => false), (_, _) => null, Limit(), CancellationToken.None);

    private void Park(string id, string reason, string? category = null) =>
        _state.Park(id, category, reason, _clock.GetUtcNow().AddHours(-1));

    private void DependsOnOne(string id) =>
        _tasks.Infos[id] = new PoolTaskInfo("Task " + id, "Body of " + id, ["src/" + id + "/**"], ["1"]);

    // ---------- not ready, waiting for a task ----------

    [Fact]
    public async Task A_not_ready_park_comes_back_after_its_dependency_merges_and_is_triaged_again()
    {
        _pool.Add("1");
        DependsOnOne("2");
        Park("2", WaitingReason);
        var implemented = new List<string>();

        var result = await RunAsync(implemented);

        Assert.Equal(["1", "2"], implemented);
        Assert.Contains("2", _tasks.Triaged);
        Assert.Empty(_state.Parked());
        var decision = Assert.Single(_state.Decisions(), d => d.Kind == DecisionKinds.PutBack);
        Assert.Equal("2", decision.WorkItemId);
        Assert.Contains("task 1 has merged", decision.Reason, StringComparison.Ordinal);
        Assert.Contains(result.Decisions, d => d.Kind == DecisionKinds.PutBack && d.WorkItemId == "2");
        Assert.Equal(["1", "2"], result.Done.Select(d => d.WorkItemId));
    }

    [Fact]
    public async Task A_not_ready_park_comes_back_after_its_dependency_is_closed()
    {
        _pool.Add("3");
        DependsOnOne("2");
        _tasks.Gone.Add("1");
        // The reason names task 9, which never merges: only the closed depends-on task 1 can bring the task back.
        Park("2", WaitingReason.Replace("task 1", "task 9", StringComparison.Ordinal));
        var implemented = new List<string>();

        await RunAsync(implemented);

        Assert.Contains("2", implemented);
        Assert.Empty(_state.Parked());
        Assert.Single(_state.Decisions(), d => d.Kind == DecisionKinds.PutBack && d.WorkItemId == "2");
    }

    [Fact]
    public async Task A_task_named_in_the_park_reason_counts_like_a_dependency()
    {
        _pool.Add("1");
        Park("2", WaitingReason);
        var implemented = new List<string>();

        await RunAsync(implemented);

        Assert.Contains("2", implemented);
        Assert.Empty(_state.Parked());
    }

    [Fact]
    public async Task A_not_ready_park_stays_while_its_dependency_is_open()
    {
        _pool.Add("3");
        DependsOnOne("2");
        Park("2", "The task could not be made ready: it waits for task 1.");
        var implemented = new List<string>();

        await RunAsync(implemented);

        Assert.Equal(["3"], implemented);
        Assert.Equal("2", Assert.Single(_state.Parked()).WorkItemId);
        Assert.DoesNotContain(_state.Decisions(), d => d.Kind == DecisionKinds.PutBack);
    }

    [Fact]
    public async Task A_merge_before_the_park_does_not_put_the_task_back()
    {
        DependsOnOne("2");
        Park("2", WaitingReason);

        var made = await RecheckAsync((id, since) => id == "1" && since < _clock.GetUtcNow().AddHours(-2));

        Assert.Empty(made);
        Assert.Single(_state.Parked());
    }

    // ---------- infrastructure ----------

    [Fact]
    public async Task An_infrastructure_park_comes_back_once_and_only_after_the_pause_ends()
    {
        // A merge undone for an infrastructure error keeps the once rule; a held lock comes back after each park (task 745).
        const string MergeLockReason = "The merge was undone: fatal: Unable to create '.git/index.lock': File exists.";
        Park("5", MergeLockReason);
        _state.Pause("Claude Code was rate limited.", _clock.GetUtcNow().AddMinutes(30), _clock.GetUtcNow());

        Assert.Empty(await RecheckAsync());
        Assert.Single(_state.Parked());

        _clock.Advance(TimeSpan.FromMinutes(31));
        var decision = Assert.Single(await RecheckAsync());
        Assert.Equal(DecisionKinds.PutBack, decision.Kind);
        Assert.Equal(PoolParkedRecheck.InfrastructureAnswer, decision.Answer);
        Assert.Contains("infrastructure error", decision.Reason, StringComparison.Ordinal);
        Assert.Empty(_state.Parked());
        Assert.Contains(_pool.List(), e => e.WorkItemId == "5");

        // It fails the same way again: the one extra try is used.
        _pool.Remove("5");
        Park("5", MergeLockReason);
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Empty(await RecheckAsync());
        Assert.Single(_state.Parked());
    }

    [Theory]
    [InlineData(ParkCode.TransientLock)]
    [InlineData(ParkCode.HelperFailed)]
    public async Task A_held_lock_or_a_failed_helper_comes_back_after_each_park_within_the_daily_cap(ParkCode code)
    {
        _state.SetFailures("5", 1, _clock.GetUtcNow());
        for (var put = 1; put <= PoolParkedRecheck.MaxPutBacksPerDay; put++)
        {
            _state.Park("5", null, LockReason, _clock.GetUtcNow(), code);
            _clock.Advance(PoolParkedRecheck.MinInfrastructureWait + TimeSpan.FromMinutes(1));

            var decision = Assert.Single(await RecheckAsync());
            Assert.Equal(PoolParkedRecheck.TransientAnswer, decision.Answer);
            Assert.Empty(_state.Parked());
            Assert.Contains(_pool.List(), e => e.WorkItemId == "5");
            Assert.Equal(1, _state.Failures("5")); // not the task's fault, and no fresh set of retries either
            _pool.Remove("5");
        }

        // The daily cap still holds.
        _state.Park("5", null, LockReason, _clock.GetUtcNow(), code);
        _clock.Advance(PoolParkedRecheck.MinInfrastructureWait + TimeSpan.FromMinutes(1));
        Assert.Empty(await RecheckAsync());
        Assert.Single(_state.Parked());
    }

    [Fact]
    public async Task An_infrastructure_park_without_a_pause_waits_before_its_extra_try()
    {
        // A lock held by another process never pauses the pool: the park waits a while, not just for the next merge.
        _state.Park("5", null, LockReason, _clock.GetUtcNow());

        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Empty(await RecheckAsync());
        Assert.Single(_state.Parked());

        _clock.Advance(PoolParkedRecheck.MinInfrastructureWait);
        Assert.Single(await RecheckAsync());
        Assert.Empty(_state.Parked());
    }

    [Fact]
    public async Task An_infrastructure_park_comes_back_when_the_pause_it_came_with_has_ended()
    {
        _state.Pause("Claude Code was rate limited.", _clock.GetUtcNow().AddMinutes(10), _clock.GetUtcNow());
        _state.Park("5", null, "The task could not be triaged: You've hit your usage limit.", _clock.GetUtcNow());

        Assert.Empty(await RecheckAsync());

        _clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Single(await RecheckAsync());
    }

    [Fact]
    public async Task A_park_that_only_mentions_the_worktree_is_not_an_infrastructure_error()
    {
        var conflict = new ParkedTask("7", null, "The merge into the integration branch conflicts in the worktree: src/A.cs.", _clock.GetUtcNow().AddDays(-1));

        Assert.Null(PoolParkedRecheck.Classify(conflict, [], []));
        Assert.Equal(PoolParkedRecheck.Cause.Infrastructure,
            PoolParkedRecheck.Classify(conflict with { Reason = "fatal: Unable to create 'C:/repo/.git/index.lock': File exists." }, [], []));

        _state.Park("7", null, conflict.Reason, conflict.ParkedAt);
        Assert.Empty(await RecheckAsync((_, _) => true));
        Assert.Single(_state.Parked());
    }

    [Fact]
    public async Task Each_put_back_is_handed_over_before_its_task_is_in_the_queue()
    {
        DependsOnOne("2");
        Park("2", WaitingReason);
        var seen = new List<(string Id, bool Queued)>();

        var made = await Recheck().RunAsync((_, _) => true, (_, _) => null, Limit(), CancellationToken.None,
            d => seen.Add((d.WorkItemId, _pool.List().Any(e => e.WorkItemId == d.WorkItemId))));

        Assert.Single(made);
        Assert.Equal([("2", false)], seen);
        Assert.Contains(_pool.List(), e => e.WorkItemId == "2");
    }

    [Fact]
    public async Task A_person_pause_keeps_an_infrastructure_park_parked()
    {
        Park("5", "The task could not be triaged: You've hit your usage limit.");
        _state.PauseByPerson(_clock.GetUtcNow());

        Assert.Empty(await RecheckAsync());
        Assert.Single(_state.Parked());
    }

    // ---------- stays for a person ----------

    [Theory]
    [InlineData("Triage says the question is about secrets, which is always left to a person.", PoolCategories.Secrets)]
    [InlineData("The task is still not ready after the master's answer. Triage says needs-human: wait for task 1.", PoolCategories.Paid)]
    [InlineData("The pool master did not decide: it waits for task 1 and the owner must choose.", null)]
    [InlineData("It failed 2 time(s) and the retries are used up: tests failed in task 1.", null)]
    [InlineData("The pool master suspects a defect in Autopilot (bug task #bug1): the worktree broke.", null)]
    public async Task A_park_a_person_must_decide_never_comes_back(string reason, string? category)
    {
        DependsOnOne("2");
        Park("2", reason, category);

        Assert.Empty(await RecheckAsync((_, _) => true));
        Assert.Single(_state.Parked());
    }

    [Fact]
    public async Task A_stay_human_park_never_comes_back_in_a_run_where_its_dependency_merges()
    {
        _pool.Add("1");
        DependsOnOne("2");
        Park("2", WaitingReason, PoolCategories.Secrets);
        var implemented = new List<string>();

        await RunAsync(implemented);

        Assert.Equal(["1"], implemented);
        Assert.Equal("2", Assert.Single(_state.Parked()).WorkItemId);
        Assert.DoesNotContain(_state.Decisions(), d => d.Kind == DecisionKinds.PutBack);
    }

    // ---------- the daily cap ----------

    [Fact]
    public async Task A_task_is_put_back_at_most_twice_a_day()
    {
        DependsOnOne("2");
        for (var i = 0; i < 2; i++)
        {
            Park("2", WaitingReason);
            Assert.Single(await RecheckAsync((_, _) => true));
            _pool.Remove("2");
            _clock.Advance(TimeSpan.FromMinutes(10));
        }

        Park("2", WaitingReason);
        Assert.Empty(await RecheckAsync((_, _) => true));
        Assert.Single(_state.Parked());

        // A new day gives new chances.
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Single(await RecheckAsync((_, _) => true));
    }

    [Fact]
    public async Task The_budget_holds_and_a_put_back_by_code_is_no_master_decision()
    {
        DependsOnOne("2");
        Park("2", WaitingReason);

        Assert.Empty(await Recheck().RunAsync((_, _) => true, (_, _) => "budget used up", Limit(), CancellationToken.None));
        Assert.Single(_state.Parked());
        Assert.Empty(_tasks.Triaged);

        // Task 747: the master's decision window is full, but putting back a task whose dependency merged is code.
        var full = new PoolDecisionLimit(() => new PoolMasterConfig { MaxDecisions = 0 }, _state, _clock);
        Assert.Single(await Recheck().RunAsync((_, _) => true, (_, _) => null, full, CancellationToken.None));
        Assert.Empty(_state.Parked());
        Assert.Empty(_state.MasterDecisionsSince(DateTimeOffset.MinValue));
    }

    private PoolDecisionLimit Limit() => new(() => _config.Master, _state, _clock);

    // ---------- Autopilot mode off ----------

    [Fact]
    public async Task With_autopilot_mode_off_no_parked_task_changes()
    {
        _config = _config with { Master = new PoolMasterConfig { AnswerHumanQuestions = false } };
        _pool.Add("1");
        DependsOnOne("2");
        Park("2", WaitingReason);
        Park("5", LockReason);
        var before = _state.Parked();
        var implemented = new List<string>();

        await RunAsync(implemented);

        Assert.Equal(["1"], implemented);
        Assert.Equal(before, _state.Parked());
        Assert.DoesNotContain(_state.Decisions(), d => d.Kind == DecisionKinds.PutBack);
        Assert.Empty(await RecheckAsync((_, _) => true));
    }

    [Fact]
    public void A_put_back_decision_is_stored_and_read_back_with_its_own_kind()
    {
        var stored = _state.AddDecision("2", DecisionKinds.PutBack, "Parked: x", "Put back.", "task 1 has merged", null, _clock.GetUtcNow());

        Assert.Equal(DecisionKinds.PutBack, stored.Kind);
        var read = Assert.Single(_state.Decisions());
        Assert.Equal(DecisionKinds.PutBack, read.Kind);
        Assert.Null(read.Category);
        Assert.Equal(DecisionKinds.PutBack, _state.Decision(read.Id)!.Kind);
    }

    [Fact]
    public void Task_ids_are_read_from_the_park_reason()
    {
        Assert.Equal(["565"], PoolParkedRecheck.NamedTasks("Waiting for task 565 to merge."));
        Assert.Equal(["12", "13", "40"], PoolParkedRecheck.NamedTasks("It needs tasks 12 and 13 first, and #40."));
        Assert.Empty(PoolParkedRecheck.NamedTasks("Running in the web UI (process 1234)."));
    }
}
