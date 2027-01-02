using Autopilot.TestSupport;
using Microsoft.Extensions.Time.Testing;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>The pool master as a script: the tests say what it answers.</summary>
internal sealed class FakeMaster : IPoolMaster
{
    public Func<MasterQuestion, MasterAnswer> Answer { get; set; } = _ => new MasterAnswer(false, null, string.Empty, "no script", PoolCategories.Other, false);

    public Func<FailureInfo, FailureVerdict> Classify { get; set; } = _ => new FailureVerdict(FailureKind.Task, string.Empty, "task failure", null);

    public List<string> Asked { get; } = [];

    public Task<MasterAnswer> DecideAsync(MasterQuestion question, CancellationToken ct)
    {
        lock (Asked) { Asked.Add(question.WorkItemId); }
        return Task.FromResult(Answer(question));
    }

    public Task<FailureVerdict> ClassifyFailureAsync(FailureInfo failure, CancellationToken ct) => Task.FromResult(Classify(failure));

    public Func<ParkReviewQuestion, ParkReview> Review { get; set; } =
        _ => new ParkReview(ParkVerdicts.Person, null, null, string.Empty, "A person should look.");

    public List<ParkReviewQuestion> Reviewed { get; } = [];

    public Task<ParkReview> ReviewParkAsync(ParkReviewQuestion question, CancellationToken ct)
    {
        lock (Reviewed) { Reviewed.Add(question); }
        return Task.FromResult(Review(question));
    }

    public Func<DoneQuestion, DoneCheck> Verify { get; set; } = _ => new DoneCheck([]);

    public List<string> Verified { get; } = [];

    public Task<DoneCheck> VerifyDoneAsync(DoneQuestion question, CancellationToken ct)
    {
        lock (Verified) { Verified.Add(question.WorkItemId); }
        return Task.FromResult(Verify(question));
    }

    /// <summary>The final outcome of a used-up budget (task 748); a person by default.</summary>
    public Func<BudgetEndQuestion, BudgetEndAnswer> BudgetEnd { get; set; } =
        _ => new BudgetEndAnswer(BudgetOutcomes.Person, "A person should look at this task.");

    public List<BudgetEndQuestion> BudgetAsked { get; } = [];

    public Task<BudgetEndAnswer> DecideBudgetEndAsync(BudgetEndQuestion question, CancellationToken ct)
    {
        lock (BudgetAsked) { BudgetAsked.Add(question); }
        return Task.FromResult(BudgetEnd(question));
    }

    /// <summary>What the master does about a task signal (task 791); it leaves the task as it is by default.</summary>
    public Func<SignalQuestion, SignalAnswer> Signal { get; set; } =
        _ => new SignalAnswer(SignalOutcomes.Leave, "The task is making progress, so it is left as it is.");

    public List<SignalQuestion> SignalAsked { get; } = [];

    public Task<SignalAnswer> DecideSignalAsync(SignalQuestion question, CancellationToken ct)
    {
        lock (SignalAsked) { SignalAsked.Add(question); }
        return Task.FromResult(Signal(question));
    }
}

/// <summary>The tasks and the repository as a script.</summary>
internal sealed class FakeTasks : IPoolTasks
{
    public string? SecurityHold { get; set; }

    public Task<string?> SecurityHoldAsync(string workItemId, CancellationToken ct) => Task.FromResult(SecurityHold);

    public Dictionary<string, PoolTaskInfo> Infos { get; } = [];

    public Dictionary<string, string> Questions { get; } = [];

    /// <summary>The open process-improvement tasks a person has not answered (ADR 0059).</summary>
    public List<ProcessImprovementItem> ProcessImprovements { get; } = [];

    /// <summary>The weekly checks of the stale-triage schedule, the tasks closed and the comments added.</summary>
    public List<WeeklyCheckItem> WeeklyChecks { get; } = [];

    public List<(string Id, string Text)> Comments { get; } = [];

    public Task<IReadOnlyList<WeeklyCheckItem>> WeeklyChecksAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WeeklyCheckItem>>([.. WeeklyChecks]);

    public Task CommentAsync(string id, string text, CancellationToken ct)
    {
        Comments.Add((id, text));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ProcessImprovementItem>> ProcessImprovementsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProcessImprovementItem>>([.. ProcessImprovements]);

    /// <summary>A whole stored triage, when the question text alone is not enough.</summary>
    public Dictionary<string, PoolTriage> State { get; } = [];

    /// <summary>Tasks without a stored triage.</summary>
    public HashSet<string> Untriaged { get; } = [];

    /// <summary>What the triage agent finds when the pool triages a task.</summary>
    public Func<string, PoolTriage> Retriage { get; set; } = _ => new PoolTriage(PoolTriageState.AgentReady, "Clear.");

    public List<string> Triaged { get; } = [];

    public Func<ImplementResult, IntegrationResult?> Integrate { get; set; } = _ => null;

    public List<(string Id, string Text)> Answers { get; } = [];

    public List<string> Retried { get; } = [];

    public List<string> Bugs { get; } = [];

    /// <summary>What was left over from a dead run, by task id; the task ids the pool asked about are in <see cref="LeftoversAsked"/>.</summary>
    public Dictionary<string, string> Leftovers { get; } = [];

    public List<string> LeftoversAsked { get; } = [];

    /// <summary>An error the source throws when the pool touches this task (a locked worktree, for example).</summary>
    public Dictionary<string, Exception> Faults { get; } = [];

    /// <summary>How many times the fault of a task is thrown before it is gone; without an entry, every time.</summary>
    public Dictionary<string, int> FaultTimes { get; } = [];

    /// <summary>A real clean-up in place of the scripted one.</summary>
    public Func<string, CancellationToken, Task<string?>>? Release { get; set; }

    public Task<string?> ReleaseLeftoversAsync(string id, CancellationToken ct)
    {
        if (Release is { } release)
        {
            return release(id, ct);
        }

        if (Faults.TryGetValue(id, out var fault))
        {
            if (FaultTimes.TryGetValue(id, out var left))
            {
                FaultTimes[id] = left - 1;
                if (left <= 1)
                {
                    Faults.Remove(id);
                }
            }

            throw fault;
        }


        lock (LeftoversAsked) { LeftoversAsked.Add(id); }
        return Task.FromResult(Leftovers.TryGetValue(id, out var said) ? said : null);
    }

    /// <summary>Tasks that are closed or missing: the pool drops them from the queue.</summary>
    public HashSet<string> Gone { get; } = [];

    public Task<bool> IsGoneAsync(string id, CancellationToken ct) => Task.FromResult(Gone.Contains(id));

    /// <summary>Task branches that are published but not in the base or integration branch yet (issue 726).</summary>
    public HashSet<string> UnmergedBranches { get; } = [];

    public Task<string?> PublishedBranchAsync(string id, CancellationToken ct) =>
        Task.FromResult(UnmergedBranches.Contains("autopilot/" + id) ? "autopilot/" + id : null);

    public Task<bool> IsBranchMergedAsync(string branch, CancellationToken ct) => Task.FromResult(!UnmergedBranches.Contains(branch));

    /// <summary>Tasks labelled person.</summary>
    public HashSet<string> Person { get; } = [];

    public Task<bool> IsPersonAsync(string id, CancellationToken ct) => Task.FromResult(Person.Contains(id));

    /// <summary>What the check of the cited work of an "already done" reason finds; null as a source that cannot check.</summary>
    public CitedWork? Cited { get; set; }

    public Task<CitedWork?> CheckCitedWorkAsync(string reason, CancellationToken ct) => Task.FromResult(Cited);

    public List<string> Unlabelled { get; } = [];

    public Task RemovePersonLabelAsync(string id, CancellationToken ct)
    {
        Unlabelled.Add(id);
        return Task.CompletedTask;
    }

    /// <summary>A real describe in place of <see cref="Infos"/>, for a test that goes through the tracker wiring.</summary>
    public Func<string, CancellationToken, Task<PoolTaskInfo?>>? Describe { get; set; }

    public Task<PoolTaskInfo?> DescribeAsync(string id, CancellationToken ct) =>
        Describe is { } describe ? describe(id, ct) : Task.FromResult<PoolTaskInfo?>(Infos.TryGetValue(id, out var info) ? info : new PoolTaskInfo("Task " + id, "Body of " + id, ["src/" + id + "/**"], []));

    public Task<PoolTriage> TriageStateAsync(string id, CancellationToken ct)
    {
        lock (Triaged)
        {
            return Task.FromResult(
                State.TryGetValue(id, out var stored) ? stored
                : Untriaged.Contains(id) ? new PoolTriage(PoolTriageState.Missing, "The task has not been triaged yet.")
                : Questions.TryGetValue(id, out var q) ? new PoolTriage(PoolTriageState.NeedsHuman, q)
                : new PoolTriage(PoolTriageState.AgentReady, "Clear."));
        }
    }

    public Task AnswerAsync(string id, string text, CancellationToken ct)
    {
        lock (Answers) { Answers.Add((id, text)); }
        return Task.CompletedTask;
    }

    public List<(string Id, string Line)> History { get; } = [];

    public Task AddHistoryAsync(string id, string line, CancellationToken ct)
    {
        lock (History) { History.Add((id, line)); }
        return Task.CompletedTask;
    }

    /// <summary>Runs while a triage is in progress (before its result is stored): a test makes triages slow with it.</summary>
    public Func<string, Task>? RetriageHook { get; set; }

    public async Task<PoolTriage> RetriageAsync(string id, CancellationToken ct)
    {
        if (RetriageHook is { } hook)
        {
            await hook(id);
        }

        var triage = Retriage(id);
        lock (Triaged)
        {
            Triaged.Add(id);
            if (triage.State != PoolTriageState.Missing)
            {
                Untriaged.Remove(id);
            }

            if (triage.State == PoolTriageState.NeedsHuman)
            {
                Questions[id] = triage.Detail;
            }
            else
            {
                Questions.Remove(id);
            }
        }

        return triage;
    }

    public Task PrepareRetryAsync(string id, CancellationToken ct)
    {
        lock (Retried) { Retried.Add(id); }
        return Task.CompletedTask;
    }

    /// <summary>What code read about a failed task, by id; none by default.</summary>
    public Dictionary<string, ParkEvidence> Evidence { get; } = [];

    public Task<ParkEvidence?> ParkEvidenceAsync(string id, CancellationToken ct) => Task.FromResult(Evidence.GetValueOrDefault(id));

    public Dictionary<string, DoneQuestion> DoneQuestions { get; } = [];

    public Func<string, DoneCheck, DoneProof?> Prove { get; set; } = (_, _) => null;

    public Task<DoneQuestion?> DoneQuestionAsync(string id, CancellationToken ct) => Task.FromResult(DoneQuestions.GetValueOrDefault(id));

    public Task<DoneProof?> ProveDoneAsync(string id, IReadOnlyList<string> criteria, DoneCheck check, CancellationToken ct) => Task.FromResult(Prove(id, check));

    public Task<string> CreateBugAsync(string sourceId, string title, string body, CancellationToken ct)
    {
        lock (Bugs) { Bugs.Add(title); }
        return Task.FromResult("#bug" + Bugs.Count);
    }

    /// <summary>Task 748: the subtasks a split created, the texts a rewrite wrote and the tasks closed as won't-do.</summary>
    public List<(string Parent, BudgetSubtask Subtask, string Id)> Subtasks { get; } = [];

    public List<string> Closed { get; } = [];

    public Task<IReadOnlyList<string>?> SplitAsync(string id, IReadOnlyList<BudgetSubtask> subtasks, CancellationToken ct)
    {
        var ids = new List<string>();
        foreach (var subtask in subtasks)
        {
            var child = "s" + (Subtasks.Count + 1);
            Subtasks.Add((id, subtask, child));
            ids.Add(child);
        }

        return Task.FromResult<IReadOnlyList<string>?>(ids);
    }

    public Task<bool> RewriteAsync(string id, string title, string body, CancellationToken ct)
    {
        var old = Infos.TryGetValue(id, out var info) ? info : new PoolTaskInfo("Task " + id, "Body of " + id, ["src/" + id + "/**"], []);
        Infos[id] = old with { Title = title, Body = body };
        return Task.FromResult(true);
    }

    public Task<bool> CloseAsync(string id, string reason, CancellationToken ct)
    {
        Closed.Add(id);
        Gone.Add(id);
        return Task.FromResult(true);
    }

    public List<(string Id, string Evidence)> ClosedDone { get; } = [];

    public Task<bool> CloseDoneAsync(string id, string evidence, CancellationToken ct)
    {
        ClosedDone.Add((id, evidence));
        Gone.Add(id);
        return Task.FromResult(true);
    }

    /// <summary>Published results whose merge still waits (the gated head is kept), by task id.</summary>
    public Dictionary<string, ImplementResult> Gated { get; } = [];

    /// <summary>The tasks whose checkpoint was made for their present text (ADR 0202): a stopped run of such a task is continued.</summary>
    public HashSet<string> CheckpointMatches { get; } = [];

    public List<string> GatedAsked { get; } = [];

    public Task<bool> CheckpointMatchesTaskAsync(string id, CancellationToken ct) => Task.FromResult(CheckpointMatches.Contains(id));

    /// <summary>The tasks whose held assertion changes a person approved and whose branch still holds the approved head.</summary>
    public HashSet<string> ApprovedHolds { get; } = [];

    public Task<bool> ApprovedAssertionHoldAsync(string id, CancellationToken ct) => Task.FromResult(ApprovedHolds.Contains(id));

    public Task<ImplementResult?> GatedEarlierAsync(string id, CancellationToken ct) {
        GatedAsked.Add(id);
        return Task.FromResult(Gated.GetValueOrDefault(id));
    }

    public Task<IntegrationResult?> IntegrateAsync(ImplementResult result, CancellationToken ct, Action? merging = null, Action? verifying = null)
    {
        merging?.Invoke();
        var merged = Integrate(result);
        Gated.Remove(result.WorkItemId);
        return Task.FromResult(merged);
    }
}

public sealed class PoolUnattendedTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 11, 28, 1, 0, 0, TimeSpan.Zero));
    private readonly FakeMaster _master = new();
    private readonly FakeTasks _tasks = new();
    private PoolConfig _config = new() { Unattended = true };

    public PoolUnattendedTests()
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

    private static ImplementResult Result(string id, ImplementOutcome outcome, string message = "ok") =>
        new(id, outcome, message, "autopilot/" + id);

    private PoolRunner Runner(Func<string, Task<ImplementResult>> implement, Func<double?>? usage = null, TimeOnly? until = null) =>
        new(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo", (id, _) => implement(id),
            new PoolRunOptions
            {
                Config = () => _config,
                RiskPaths = () => _riskPaths,
                Master = _master,
                Tasks = _tasks,
                State = _state,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                UsagePercent = usage,
                Until = until,
                PollInterval = TimeSpan.FromMilliseconds(20),
                Wait = (wait, _) => { lock (_waits) { _waits.Add(wait); } return Task.CompletedTask; },
                Jitter = () => 0,
            });

    // The free pauses the pool waited (task 745); a test never waits on a sleep.
    private readonly List<TimeSpan> _waits = [];

    private Task<PoolRunResult> RunAsync(Func<string, Task<ImplementResult>> implement, int? limit = null, Func<double?>? usage = null, TimeOnly? until = null) =>
        Runner(implement, usage, until).RunAsync(limit, Path.Combine(_temp, "report"), CancellationToken.None).NotCrashedAsync();

    [Fact]
    public async Task A_run_reports_the_recorded_stop_time_when_given_one_and_none_when_the_lock_refuses_it()
    {
        var reported = new List<DateTimeOffset?>();
        PoolRunner Build(DateTimeOffset? untilAt, ProjectRunLock runLock) =>
            new(_pool, new RunStore(_workspace, "demo"), runLock, "demo", (id, _) => Task.FromResult(Result(id, ImplementOutcome.Published)),
                new PoolRunOptions
                {
                    Config = () => _config, RiskPaths = () => _riskPaths, Master = _master, Tasks = _tasks, State = _state,
                    TaskLock = new TaskRunLock(_workspace, _ => false), Clock = _clock,
                    Until = new TimeOnly(6, 0), UntilAt = untilAt, OnStarted = reported.Add,
                    PollInterval = TimeSpan.FromMilliseconds(20), Wait = (_, _) => Task.CompletedTask, Jitter = () => 0,
                });
        var recorded = _clock.GetUtcNow().AddHours(2);

        await Build(recorded, new ProjectRunLock(_workspace, _ => false)).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);
        await Build(null, new ProjectRunLock(_workspace, _ => false)).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        Assert.Equal(recorded, reported[0]);
        Assert.InRange(reported[1]!.Value, _clock.GetUtcNow(), _clock.GetUtcNow().AddHours(25));

        using var held = new ProjectRunLock(_workspace, _ => true, () => 999, _clock).Acquire("demo", "pool run");
        await Assert.ThrowsAsync<RunLockHeldException>(() => Build(null, new ProjectRunLock(_workspace, _ => true, () => 1000, _clock)).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None));
        Assert.Equal(2, reported.Count);
    }

    private void Add(params string[] ids)
    {
        foreach (var id in ids)
        {
            _pool.Add(id);
        }
    }

    private List<string> QueueIds() => [.. _pool.List().Select(e => e.WorkItemId)];

    private Autopilot.Core.Tasks.LocalTaskService LocalTasks(params (string Title, string[] Labels)[] tasks)
    {
        var local = new Autopilot.Core.Tasks.LocalTaskService(_workspace, "demo");
        foreach (var (title, labels) in tasks)
        {
            local.Add(title, null, labels);
        }

        return local;
    }

    // ---------- urgent (ADR 0271) ----------

    [Fact]
    public void An_urgent_task_goes_to_the_front_behind_earlier_urgent_ones_and_a_hand_move_stays()
    {
        var local = LocalTasks(("a", []), ("b", []), ("c", []), ("u1", ["urgent"]), ("u2", ["Urgent"]), ("late", []));
        Add("1", "2", "3", "4", "5");
        Assert.Equal(["4", "5", "1", "2", "3"], QueueIds());
        Assert.True(_pool.List()[0].Urgent);
        Assert.False(_pool.List()[2].Urgent);

        // A person's move stays: the label is already there, so a repeat of it moves nothing.
        Assert.True(_pool.Move("5", 4));
        local.ChangeLabels(5, ["urgent"], null);
        Assert.Equal(["4", "1", "2", "5", "3"], QueueIds());

        // Added later to a waiting task: it moves once; removing the label does not move it back.
        Add("6");
        local.ChangeLabels(6, ["urgent"], null);
        Assert.Equal(["4", "6", "1", "2", "5", "3"], QueueIds());
        Assert.True(_pool.Move("6", 5));
        local.ChangeLabels(6, null, ["urgent"]);
        Assert.Equal(["4", "1", "2", "5", "6", "3"], QueueIds());
    }

    [Fact]
    public async Task An_urgent_task_starts_first_unless_it_waits_for_a_dependency()
    {
        LocalTasks(("a", []), ("b", []), ("dependent", ["urgent"]), ("urgent", ["urgent"]));
        Add("1", "2", "3", "4");
        Assert.Equal(["3", "4", "1", "2"], QueueIds());
        _config = new PoolConfig { Concurrency = 1 };
        _tasks.Infos["3"] = new PoolTaskInfo("Dependent", string.Empty, ["docs/**"], ["2"]);
        var calls = new List<string>();

        var result = await RunAsync(id => { lock (calls) { calls.Add(id); } return Task.FromResult(Result(id, ImplementOutcome.Published)); });

        Assert.Equal(4, result.Done.Count);
        Assert.Equal(["4", "1", "2", "3"], calls);
    }

    // ---------- settings ----------

    [Fact]
    public void Pool_settings_default_to_attended_one_agent_and_an_integration_branch()
    {
        var pool = new AutopilotConfig().Pool;
        Assert.False(pool.Unattended);
        Assert.Equal(1, pool.Concurrency);
        Assert.True(pool.Integration.Enabled);
        Assert.Equal("draft", pool.Integration.FinalPr);
        Assert.Equal(PoolCategories.All, pool.AlwaysAsk);
        Assert.Equal(1, pool.OnFailure.Retries);
        Assert.Empty(ConfigLoader.Validate(new AutopilotConfig()));
    }

    [Fact]
    public void Pool_settings_are_read_from_the_file_and_checked()
    {
        var config = ConfigLoader.Parse("""{ "pool": { "unattended": true, "concurrency": 2, "master": { "model": "sonnet", "maxDecisionsPerRun": 3 }, "budget": { "maxAgentRuns": 6, "stopAtUsagePercent": 80 }, "integration": { "branch": "integration/night" } } }""");
        Assert.True(config.Pool.Unattended);
        Assert.Equal(2, config.Pool.Concurrency);
        Assert.Equal("sonnet", config.Pool.Master.Model);
        Assert.Equal(6, config.Pool.Budget.MaxAgentRuns);
        Assert.Empty(ConfigLoader.Validate(config));

        Assert.Contains(ConfigLoader.Validate(config with { Pool = config.Pool with { Concurrency = 5 } }), p => p.Contains("pool.concurrency", StringComparison.Ordinal));
        Assert.Contains(ConfigLoader.Validate(config with { Pool = config.Pool with { Concurrency = 0 } }), p => p.Contains("pool.concurrency", StringComparison.Ordinal));
        Assert.Contains(ConfigLoader.Validate(config with { Pool = config.Pool with { AlwaysAsk = ["secrets", "gossip"] } }), p => p.Contains("gossip", StringComparison.Ordinal));
        Assert.Contains(ConfigLoader.Validate(config with { Pool = config.Pool with { Integration = new IntegrationConfig { Branch = "main" } } }), p => p.Contains("integration/<name>", StringComparison.Ordinal));
        Assert.Contains(ConfigLoader.Validate(config with { BaseBranch = "integration/night" }), p => p.Contains("same as the base branch", StringComparison.Ordinal));
        Assert.Contains(ConfigLoader.Validate(config with { Pool = config.Pool with { Integration = new IntegrationConfig { FinalPr = "ready" } } }), p => p.Contains("draft", StringComparison.Ordinal));
        Assert.Contains(ConfigLoader.Validate(config with { Pool = config.Pool with { Budget = new PoolBudgetConfig { StopAtUsagePercent = 0 } } }), p => p.Contains("stopAtUsagePercent", StringComparison.Ordinal));
    }

    // ---------- the pool master ----------

    [Fact]
    public async Task A_question_with_a_recommendation_is_answered_by_the_master_and_the_task_runs_again()
    {
        Add("1");
        _tasks.Questions["1"] = "Which backoff? Option 1: fixed delay. Option 2: exponential (recommended).";
        _master.Answer = _ => new MasterAnswer(true, 2, "Use exponential backoff.", "It is the recommended option and easy to change.", PoolCategories.Other, true);
        var calls = 0;

        var result = await RunAsync(id => { calls++; return Task.FromResult(Result(id, ImplementOutcome.Published)); });

        Assert.Equal(1, calls); // the stored needs-human verdict is handled before any implement run
        Assert.Single(result.Done);
        Assert.Empty(result.Parked);
        var written = Assert.Single(_tasks.Answers);
        Assert.Contains("Answer: option 2 (pool master)", written.Text, StringComparison.Ordinal);
        Assert.Contains("Reason: It is the recommended option", written.Text, StringComparison.Ordinal);
        var decision = Assert.Single(_state.Decisions());
        Assert.Equal(DecisionKinds.Answer, decision.Kind);
        Assert.Equal("1", decision.WorkItemId);
        Assert.Equal(3, result.AgentRuns); // master, triage again, implement
        Assert.Contains("Decisions of the pool master (1)", File.ReadAllText(result.ReportPath!), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_untriaged_task_is_triaged_before_it_is_implemented_and_counts_one_run()
    {
        Add("1");
        _tasks.Untriaged.Add("1");
        var calls = 0;

        var result = await RunAsync(id => { calls++; return Task.FromResult(Result(id, ImplementOutcome.Published)); });

        Assert.Equal(["1"], _tasks.Triaged);
        Assert.Equal(1, calls);
        Assert.Single(result.Done);
        Assert.Empty(_master.Asked);
        Assert.Equal(2, result.AgentRuns); // triage, implement
    }

    [Fact]
    public async Task A_triage_that_went_stale_because_the_branch_moved_is_run_again_and_not_parked()
    {
        // ADR 0212: a moved branch no longer makes a triage stale in the pool's store; a Missing result (here: no result
        // the first time) is still asked again, once, and the task runs.
        Add("1");
        _tasks.Untriaged.Add("1");
        var triages = 0;
        _tasks.Retriage = _ => ++triages == 1
            ? new PoolTriage(PoolTriageState.Missing, "The text of the task changed since it was triaged.") { Why = "the task text changed" }
            : new PoolTriage(PoolTriageState.AgentReady, "Clear.");

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Single(result.Done);
        Assert.Empty(result.Parked);
        Assert.Equal(2, _tasks.Triaged.Count);
        Assert.Equal(3, result.AgentRuns); // triage, triage again, implement
    }

    [Fact]
    public async Task A_triage_run_that_gives_no_result_does_not_park_with_a_branch_kept_moving_reason()
    {
        Add("1");
        _tasks.Untriaged.Add("1");
        _tasks.Retriage = _ => new PoolTriage(PoolTriageState.Missing, "The triage gave no result.");

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Empty(result.Done);
        Assert.Equal(3, _tasks.Triaged.Count); // the triage and its two helper-failure retries, never a branch-moved loop
        Assert.Equal(3, result.AgentRuns);
        Assert.DoesNotContain("kept moving", Assert.Single(_state.Parked()).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_untriaged_task_with_a_question_goes_to_the_master_after_its_triage()
    {
        Add("1");
        _tasks.Untriaged.Add("1");
        var triages = 0;
        _tasks.Retriage = _ => ++triages == 1
            ? new PoolTriage(PoolTriageState.NeedsHuman, "Which backoff? Option 1: fixed. Option 2: exponential (recommended).")
            : new PoolTriage(PoolTriageState.AgentReady, "Clear now.");
        _master.Answer = _ => new MasterAnswer(true, 2, "Use exponential backoff.", "Recommended and easy to change.", PoolCategories.Other, true);

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Single(result.Done);
        Assert.Empty(result.Parked);
        Assert.Equal(["1"], _master.Asked);
        Assert.Contains("Answer: option 2 (pool master)", Assert.Single(_tasks.Answers).Text, StringComparison.Ordinal);
        Assert.Equal(4, result.AgentRuns); // triage, master, triage, implement
    }

    [Fact]
    public async Task A_master_pick_of_option_2_reaches_the_second_triage_as_a_fact_and_the_task_is_agent_ready()
    {
        Add("1");
        _tasks.State["1"] = new PoolTriage(PoolTriageState.NeedsHuman, "Which backoff?") { Options = ["fixed", "exponential"], Recommended = 1 };
        _tasks.Retriage = id => _tasks.Answers.Any(a => a.Id == id && a.Text.Contains("Decided (pool master): option 2 — exponential", StringComparison.Ordinal))
            ? new PoolTriage(PoolTriageState.AgentReady, "Clear now.")
            : new PoolTriage(PoolTriageState.NeedsHuman, "The answer is not a fact.");
        MasterQuestion? seen = null;
        _master.Answer = q => { seen = q; return new MasterAnswer(true, 2, string.Empty, "Easy to change.", PoolCategories.Other, true); };

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Single(result.Done);
        Assert.Empty(result.Parked);
        Assert.Empty(_state.Parked());
        Assert.Equal(["fixed", "exponential"], seen!.Options);
        Assert.Equal(1, seen.Recommended);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(null)]
    public async Task A_master_option_outside_the_list_counts_as_no_answer(int? option)
    {
        Add("1");
        _tasks.State["1"] = new PoolTriage(PoolTriageState.NeedsHuman, "Which backoff?") { Options = ["fixed", "exponential"], Recommended = 1 };
        _master.Answer = _ => new MasterAnswer(true, option, "Use exponential.", "Fine.", PoolCategories.Other, true);

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Empty(_tasks.Answers);
        Assert.Empty(_tasks.Triaged);
        Assert.Empty(result.Done);
        Assert.Contains("did not decide", Assert.Single(_state.Parked()).Reason, StringComparison.Ordinal);
    }

    // ---------- the default instead of a park (Autopilot mode, ADR 0036) ----------

    private IReadOnlyList<string> _riskPaths = [];

    // The master picks option 2 and the second triage still says needs-human; the question's safe default is option 1.
    private void StillNeedsHumanAfterTheAnswer(string id = "1", string? topic = null, string body = "Body", PathSource source = PathSource.Triage)
    {
        _tasks.Infos[id] = new PoolTaskInfo("Backoff", body, ["src/" + id + "/**"], [], Topic: topic, PathSource: source);
        _tasks.State[id] = new PoolTriage(PoolTriageState.NeedsHuman, "Which backoff?") { Options = ["fixed", "exponential"], Recommended = 1 };
        _tasks.Retriage = _ => new PoolTriage(PoolTriageState.NeedsHuman, "Which backoff?") { Options = ["fixed", "exponential"], Recommended = 1 };
        _master.Answer = _ => new MasterAnswer(true, 2, string.Empty, "Easy to change.", PoolCategories.Other, true);
    }

    private void AutopilotModeOn() => new WorkspaceSettings(_workspace).SetAutopilotMode(true);

    [Fact]
    public async Task In_autopilot_mode_a_task_that_is_still_needs_human_gets_the_default_option_and_is_not_parked()
    {
        AutopilotModeOn();
        Add("1");
        StillNeedsHumanAfterTheAnswer();

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Single(result.Done);
        Assert.Empty(result.Parked);
        Assert.Empty(_state.Parked());
        Assert.Contains(_tasks.Answers, a => a.Text.StartsWith("Assumed (pool master): option 1 — fixed", StringComparison.Ordinal));
        var decision = Assert.Single(_state.Decisions(), d => d.SelfAnsweredForHuman);
        Assert.Equal(DecisionKinds.Answer, decision.Kind);
        Assert.Equal("option 1 — fixed", decision.Answer);
        Assert.DoesNotContain(result.Parked, p => p.Reason.Contains(ParkTexts.StillNotReadyPrefix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_autopilot_mode_off_a_task_that_is_still_needs_human_parks_as_before()
    {
        Add("1");
        StillNeedsHumanAfterTheAnswer();

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Empty(result.Done);
        Assert.StartsWith(ParkTexts.StillNotReadyPrefix, Assert.Single(_state.Parked()).Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(_tasks.Answers, a => a.Text.Contains("Assumed (pool master)", StringComparison.Ordinal));
        Assert.DoesNotContain(_state.Decisions(), d => d.SelfAnsweredForHuman);
    }

    [Theory]
    [InlineData("contracts")]
    [InlineData("stored-data")]
    [InlineData("rules")]
    [InlineData("settings")]
    [InlineData("secrets")]
    [InlineData("paid")]
    [InlineData(Autopilot.Core.Net.LinkTrust.Topic)] // ADR 0275: only a person trusts a site
    public async Task In_autopilot_mode_an_always_a_person_category_gets_no_default(string topic)
    {
        AutopilotModeOn();
        Add("1");
        StillNeedsHumanAfterTheAnswer(topic: topic);

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Empty(result.Done);
        Assert.Single(_state.Parked());
        Assert.DoesNotContain(_tasks.Answers, a => a.Text.Contains("Assumed (pool master)", StringComparison.Ordinal));
        Assert.DoesNotContain(_state.Decisions(), d => d.Answer.StartsWith("option 1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_category_in_stayHuman_gets_no_default()
    {
        AutopilotModeOn();
        _state.SetOverride(new PoolOverride(null, null, null, null, null, ["other"]));
        Add("1");
        StillNeedsHumanAfterTheAnswer(topic: PoolCategories.Other);

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Empty(result.Done);
        Assert.DoesNotContain(_tasks.Answers, a => a.Text.Contains("Assumed (pool master)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_security_question_filed_as_other_gets_no_default_even_in_autopilot_mode()
    {
        AutopilotModeOn();
        Add("1");
        StillNeedsHumanAfterTheAnswer(topic: PoolCategories.Other, body: "Change how the login checks the password.");

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Empty(result.Done);
        Assert.StartsWith(ParkTexts.StillNotReadyPrefix, Assert.Single(_state.Parked()).Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(_tasks.Answers, a => a.Text.Contains("Assumed (pool master)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_body_that_only_forbids_to_touch_tokens_still_gets_no_default()
    {
        // ADR 0345 narrows only the hold of a finished change; here nothing is known about the change yet.
        AutopilotModeOn();
        Add("1");
        StillNeedsHumanAfterTheAnswer(topic: PoolCategories.Other, body: "Import the daily prices. Do not change anything about tokens or access.");

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Empty(result.Done);
        Assert.Single(_state.Parked());
        Assert.DoesNotContain(_tasks.Answers, a => a.Text.Contains("Assumed (pool master)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_task_on_a_risk_path_gets_no_default_even_in_autopilot_mode()
    {
        AutopilotModeOn();
        _riskPaths = ["src/1/**"];
        Add("1");
        StillNeedsHumanAfterTheAnswer(topic: PoolCategories.Other);

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Empty(result.Done);
        Assert.StartsWith(ParkTexts.StillNotReadyPrefix, Assert.Single(_state.Parked()).Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(_tasks.Answers, a => a.Text.Contains("Assumed (pool master)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Undo_of_a_default_applied_decision_reopens_the_question_and_parks_the_task_again()
    {
        AutopilotModeOn();
        Add("1");
        StillNeedsHumanAfterTheAnswer();
        await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));
        var decision = Assert.Single(SelfAnsweredAudit.List(_state), d => d.Answer.StartsWith("option 1", StringComparison.Ordinal));

        Assert.True(SelfAnsweredAudit.Undo(_state, _pool, null, decision.Id, "me", _clock.GetUtcNow()));

        Assert.NotNull(_state.Decision(decision.Id)!.RevertedAt);
        Assert.DoesNotContain(SelfAnsweredAudit.List(_state), d => d.Id == decision.Id);
        Assert.Single(_state.Parked());
        Assert.Contains(_pool.List(), e => e.WorkItemId == "1");
    }

    [Fact]
    public void Retracting_the_answers_also_removes_the_assumption_block()
    {
        var body = "Task text.\n\n" + MasterGuard.AssumedLine(1, ["fixed", "exponential"], "Safe default.") + "\n\nA person's line.";

        var retracted = MasterGuard.RetractAnswers(body);

        Assert.DoesNotContain("Assumed (pool master)", retracted, StringComparison.Ordinal);
        Assert.DoesNotContain("Safe default", retracted, StringComparison.Ordinal);
        Assert.Contains("A person's line.", retracted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_untriaged_tasks_at_once_are_both_triaged_answered_and_implemented()
    {
        Add("1", "2");
        _config = _config with { Concurrency = 2, Budget = new PoolBudgetConfig { MaxAgentRuns = 8 } };
        _tasks.Infos["1"] = new PoolTaskInfo("One", string.Empty, ["src/a/**"], []);
        _tasks.Infos["2"] = new PoolTaskInfo("Two", string.Empty, ["src/b/**"], []);
        _tasks.Untriaged.Add("1");
        _tasks.Untriaged.Add("2");
        var seen = new HashSet<string>();
        _tasks.Retriage = id =>
        {
            lock (seen) { seen.Add(id); }
            return id == "1" && !_tasks.Answers.Any(a => a.Id == "1")
                ? new PoolTriage(PoolTriageState.NeedsHuman, "Which order? Option 1: by name (recommended).")
                : new PoolTriage(PoolTriageState.AgentReady, "Clear.");
        };
        _master.Answer = _ => new MasterAnswer(true, 1, "By name.", "Recommended.", PoolCategories.Other, true);
        var peak = new Peak { WaitForTogether = 2 };

        var result = await RunAsync(id => peak.RunAsync(id));

        Assert.Equal(["1", "2"], result.Done.Select(d => d.WorkItemId).Order());
        Assert.Empty(result.Parked);
        Assert.Equal(["1"], _master.Asked);
        Assert.Equal(2, peak.Max);
        Assert.Equal(6, result.AgentRuns); // task 1: triage, master, triage, implement; task 2: triage, implement
    }

    [Fact]
    public async Task A_task_that_is_still_needs_human_after_the_answer_is_parked_with_the_triage_verdict()
    {
        Add("1");
        _tasks.Questions["1"] = "Which order? Option 1: by name.";
        _tasks.Retriage = _ => new PoolTriage(PoolTriageState.NeedsHuman, "The answer does not say who owns the sorting.");
        _master.Answer = _ => new MasterAnswer(true, 1, "By name.", "Fine.", PoolCategories.Other, true);
        var calls = 0;

        var result = await RunAsync(id => { calls++; return Task.FromResult(Result(id, ImplementOutcome.Published)); });

        Assert.Equal(0, calls);
        var parked = Assert.Single(_state.Parked());
        Assert.Contains("still not ready after the master's answer", parked.Reason, StringComparison.Ordinal);
        Assert.Contains("needs-human", parked.Reason, StringComparison.Ordinal);
        Assert.Contains("who owns the sorting", parked.Reason, StringComparison.Ordinal);
        Assert.Single(result.Parked);
    }

    [Fact]
    public async Task After_one_answer_that_leaves_the_task_needs_human_the_master_is_not_asked_the_same_question_again()
    {
        Add("1");
        _tasks.Questions["1"] = "A person already decided. Should it stay parked?";
        _tasks.Retriage = _ => new PoolTriage(PoolTriageState.NeedsHuman, "A person already decided. Should it stay parked?");
        _master.Answer = _ => new MasterAnswer(true, 1, "Keep it parked.", "A person decided.", PoolCategories.Other, true);

        // The re-check puts a not-ready park back (it keeps what it remembers), so the same task comes round again.
        async Task<ParkedTask> Round()
        {
            await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));
            var parked = Assert.Single(_state.Parked());
            _state.RemoveParked("1");
            _pool.Add("1");
            _clock.Advance(TimeSpan.FromHours(1));
            return parked;
        }

        var first = await Round();
        var second = await Round();
        var third = await Round();

        Assert.Equal(["1"], _master.Asked);
        Assert.StartsWith(ParkTexts.StillNotReadyPrefix, first.Reason, StringComparison.Ordinal);
        Assert.StartsWith(ParkTexts.MasterStoppedPrefix + "1 time", second.Reason, StringComparison.Ordinal);
        Assert.Contains("triage asked again after the answer", second.Reason, StringComparison.Ordinal);
        Assert.Contains("Should it stay parked?", second.Reason, StringComparison.Ordinal);
        Assert.StartsWith(ParkTexts.MasterStoppedPrefix + "1 time", third.Reason, StringComparison.Ordinal);
        Assert.Equal(1, _state.Decisions().Count(d => d.Kind == DecisionKinds.Answer));
        // The re-check leaves this park for a person.
        Assert.Null(PoolParkedRecheck.Classify(third, [], []));
    }

    [Fact]
    public async Task A_person_putting_the_task_back_lets_the_master_answer_it_again()
    {
        Add("1");
        _tasks.Questions["1"] = "Which order?";
        _tasks.Retriage = _ => new PoolTriage(PoolTriageState.NeedsHuman, "Which owner?");
        _master.Answer = _ => new MasterAnswer(true, 1, "By name.", "Fine.", PoolCategories.Other, true);
        _state.CountMasterAnswerLeftOpen("1");
        _state.CountMasterAnswerLeftOpen("1");

        await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));
        Assert.Empty(_master.Asked);
        Assert.StartsWith(ParkTexts.MasterStoppedPrefix, Assert.Single(_state.Parked()).Reason, StringComparison.Ordinal);

        _state.Unpark("1");
        _pool.Add("1");
        await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Equal(["1"], _master.Asked);
        Assert.Equal(1, _state.MasterAnswersLeftOpen("1"));
    }

    [Fact]
    public async Task Triage_asking_again_what_the_master_answered_parks_the_task_without_a_new_answer()
    {
        Add("1");
        const string question = "Who creates and switches on the automation in the workspace after the merge? Option 1: the agent. Option 2: a person.";
        _tasks.Questions["1"] = question;
        _master.Answer = _ => new MasterAnswer(true, 2, "A person does it after the merge.", "Fine.", PoolCategories.Other, true);
        _state.AddDecision("1", DecisionKinds.Answer, "Who creates and switches on the automation in the workspace after the merge?", "option 2 — a person", "Fine.", PoolCategories.Other, DateTimeOffset.UtcNow);

        await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Empty(_master.Asked);
        var park = Assert.Single(_state.Parked());
        Assert.StartsWith(ParkTexts.MasterStoppedPrefix, park.Reason, StringComparison.Ordinal);
        Assert.Contains("triage asked again after the answer", park.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_different_question_after_an_answer_is_still_put_to_the_master()
    {
        Add("1");
        _tasks.Questions["1"] = "Which retry limit should the scheduler use?";
        _master.Answer = _ => new MasterAnswer(true, 1, "Three.", "Fine.", PoolCategories.Other, true);
        _state.AddDecision("1", DecisionKinds.Answer, "Who creates and switches on the automation in the workspace after the merge?", "option 2 — a person", "Fine.", PoolCategories.Other, DateTimeOffset.UtcNow);

        await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Equal(["1"], _master.Asked);
    }

    [Fact]
    public void A_reverted_or_other_task_answer_does_not_count_as_an_earlier_answer()
    {
        var at = DateTimeOffset.UtcNow;
        var other = new PoolDecision(1, "2", DecisionKinds.Answer, "Who creates the automation after the merge?", "a", "r", null, at, null);
        var undone = new PoolDecision(2, "1", DecisionKinds.Answer, "Who creates the automation after the merge?", "a", "r", null, at, at);
        Assert.Equal(0, TriageRepeat.Answered("1", "Who creates the automation after the merge?", [other, undone]));
    }

    private const string SelectionQuestion = "What should happen to the selection when the list reloads?";

    private PoolDecision Earlier(string option, string[] options, bool self = false, string question = SelectionQuestion, string task = "1") =>
        _state.AddDecision(task, DecisionKinds.Answer, question, "option 2", "Easy to change.", PoolCategories.Other, DateTimeOffset.UtcNow, self, option, options);

    private async Task<PoolRunResult> RunAskedAgainAsync(string[] options)
    {
        Add("1");
        _tasks.State["1"] = new PoolTriage(PoolTriageState.NeedsHuman, SelectionQuestion) { Options = options, Recommended = 1 };
        _tasks.Retriage = id => _tasks.Answers.Any(a => a.Id == id)
            ? new PoolTriage(PoolTriageState.AgentReady, "Clear now.")
            : new PoolTriage(PoolTriageState.NeedsHuman, "Not answered.");
        return await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));
    }

    [Fact]
    public async Task A_decision_is_carried_over_when_triage_puts_the_options_in_another_order()
    {
        var first = Earlier("Keep the selection", ["Clear the selection", "Keep the selection"]);

        var result = await RunAskedAgainAsync(["Keep the selection", "Clear the selection"]);

        Assert.Empty(_master.Asked);
        Assert.Single(result.Done);
        var written = Assert.Single(_tasks.Answers).Text;
        Assert.Contains("Answer: option 1 (pool master)", written, StringComparison.Ordinal);
        Assert.Contains("Decided (pool master): option 1 — Keep the selection", written, StringComparison.Ordinal);
        var carried = Assert.Single(_state.Decisions(), d => d.CarriedFrom is not null);
        Assert.Equal(first.Id, carried.CarriedFrom);
        Assert.Equal("Keep the selection", carried.ChosenOption);
    }

    [Fact]
    public async Task A_decision_is_carried_over_when_the_option_is_reworded()
    {
        Earlier("Keep the selection", ["Clear the selection", "Keep the selection"]);

        await RunAskedAgainAsync(["Drop everything that was selected", "Keep the current selection"]);

        Assert.Empty(_master.Asked);
        Assert.Contains("option 2 — Keep the current selection", Assert.Single(_tasks.Answers).Text, StringComparison.Ordinal);
        Assert.NotNull(Assert.Single(_state.Decisions(), d => d.CarriedFrom is not null));
    }

    [Fact]
    public async Task A_self_answered_decision_is_carried_over_as_well()
    {
        Earlier("Keep the selection", ["Clear the selection", "Keep the selection"], self: true);

        await RunAskedAgainAsync(["Keep the selection", "Clear the selection"]);

        Assert.Empty(_master.Asked);
        var carried = Assert.Single(_state.Decisions(), d => d.CarriedFrom is not null);
        Assert.True(carried.SelfAnsweredForHuman);
    }

    [Fact]
    public async Task A_question_with_no_option_like_the_chosen_one_is_not_carried_over_and_goes_the_old_way()
    {
        Earlier("Keep the selection", ["Clear the selection", "Keep the selection"]);

        await RunAskedAgainAsync(["Reload the page", "Show a dialog"]);

        // No guess: the repeat guard of ADR 0062 parks it for a person, as before.
        Assert.Empty(_tasks.Answers);
        Assert.DoesNotContain(_state.Decisions(), d => d.CarriedFrom is not null);
        Assert.Single(_state.Parked());
    }

    [Fact]
    public async Task An_undone_decision_is_never_carried_over()
    {
        var first = Earlier("Keep the selection", ["Clear the selection", "Keep the selection"]);
        _state.Revert(first.Id, DateTimeOffset.UtcNow);
        _master.Answer = _ => new MasterAnswer(true, 1, string.Empty, "Easy to change.", PoolCategories.Other, true);

        await RunAskedAgainAsync(["Keep the selection", "Clear the selection"]);

        Assert.Equal(["1"], _master.Asked);
        Assert.DoesNotContain(_state.Decisions(), d => d.CarriedFrom is not null);
    }

    [Fact]
    public void A_carried_decision_stops_counting_when_the_decision_it_came_from_is_undone()
    {
        var at = DateTimeOffset.UtcNow;
        var options = new[] { "Clear the selection", "Keep the selection" };
        var origin = new PoolDecision(1, "1", DecisionKinds.Answer, SelectionQuestion, "option 2", "r", null, at, at, false, "Keep the selection", options);
        var carried = new PoolDecision(2, "1", DecisionKinds.Answer, SelectionQuestion, "option 2", "r", null, at, null, false, "Keep the selection", options, 1);

        Assert.Null(TriageRepeat.Match("1", SelectionQuestion, options, [origin, carried]));
        Assert.NotNull(TriageRepeat.Match("1", SelectionQuestion, options, [carried with { CarriedFrom = null }]));
    }

    [Fact]
    public void Two_options_that_both_fit_the_chosen_one_are_not_guessed()
    {
        var options = new[] { "Keep the selection", "Keep the selection when it reloads" };
        var d = new PoolDecision(1, "1", DecisionKinds.Answer, SelectionQuestion, "option 1", "r", null, DateTimeOffset.UtcNow, null, false, "Keep the selection", options);

        Assert.Null(TriageRepeat.Match("1", SelectionQuestion, ["Keep the selection", "Keep the selection always"], [d]));
    }

    [Fact]
    public async Task An_answer_that_makes_the_task_agent_ready_forgets_the_count()
    {
        Add("1");
        _tasks.Questions["1"] = "Which order?";
        _master.Answer = _ => new MasterAnswer(true, 1, "By name.", "Fine.", PoolCategories.Other, true);
        _state.CountMasterAnswerLeftOpen("1");

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Single(result.Done);
        Assert.Equal(0, _state.MasterAnswersLeftOpen("1"));
    }

    [Fact]
    public async Task A_triage_that_gives_no_result_is_parked_with_its_error_and_the_pool_goes_on()
    {
        Add("1", "2");
        _tasks.Untriaged.Add("1");
        _tasks.Retriage = _ => new PoolTriage(PoolTriageState.Missing, "The triage agent failed: timeout");

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Equal(["2"], result.Done.Select(d => d.WorkItemId));
        var parked = Assert.Single(_state.Parked());
        Assert.Equal("1", parked.WorkItemId);
        Assert.Contains("could not be triaged", parked.Reason, StringComparison.Ordinal);
        Assert.Contains("timeout", parked.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_question_triage_files_under_secrets_is_parked_without_asking_the_master_and_the_pool_goes_on()
    {
        Add("1", "2");
        _tasks.Infos["1"] = new PoolTaskInfo("Send a key", "The client needs a key.", ["src/1/**"], [], Topic: PoolCategories.Secrets);
        _tasks.Questions["1"] = "Which API key should the client send?";
        var result = await RunAsync(id => Task.FromResult(id == "1" ? Result(id, ImplementOutcome.NotReady, "needs-human") : Result(id, ImplementOutcome.Published)));

        Assert.Empty(_master.Asked);
        Assert.Equal(["2"], result.Done.Select(d => d.WorkItemId));
        var parked = Assert.Single(_state.Parked());
        Assert.Equal("1", parked.WorkItemId);
        Assert.Equal(PoolCategories.Secrets, parked.Category);
        Assert.Contains("Triage says the question is about secrets", parked.Reason, StringComparison.Ordinal);
        Assert.Empty(_pool.List());
    }

    [Theory]
    [InlineData("secrets", true)]
    [InlineData("paid", true)]
    [InlineData("other", false)]
    public async Task The_masters_own_category_or_an_irreversible_answer_parks_the_task(string category, bool reversible)
    {
        Add("1");
        _tasks.Questions["1"] = "Should the list be sorted by name or by date?";
        _master.Answer = _ => new MasterAnswer(true, 1, "By name.", "Looks right.", category, reversible);

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.NotReady, "needs-human")));

        Assert.Single(_master.Asked);
        Assert.Empty(_tasks.Answers);
        Assert.Empty(result.Done);
        Assert.Single(_state.Parked());
        Assert.Empty(_state.Decisions());
    }

    [Fact]
    public async Task At_the_decision_limit_the_task_waits_in_the_queue_and_gets_its_decision_when_the_window_moves()
    {
        // Task 747 acceptance: limit 2, three questions. The third waits, is never parked, and is answered once the
        // first decision has left the window.
        Add("1", "2", "3");
        foreach (var id in new[] { "1", "2", "3" })
        {
            _tasks.Questions[id] = "Sort by name or by date?";
        }

        _config = _config with { Master = new PoolMasterConfig { MaxDecisions = 2, DecisionWindowHours = 6 } };
        _master.Answer = _ => new MasterAnswer(true, 1, "By name.", "Fine.", PoolCategories.Other, true);
        var seen = new HashSet<string>();
        var run = RunAsync(id => Task.FromResult(seen.Add(id) ? Result(id, ImplementOutcome.NotReady, "needs-human") : Result(id, ImplementOutcome.Published)));

        var held = await WaitForSlotAsync("3", d => d.StartsWith(PoolDecisionLimit.WaitPrefix, StringComparison.Ordinal), run);
        Assert.Contains("2 decisions in 6 h", held, StringComparison.Ordinal);
        Assert.Equal(["1", "2"], _master.Asked);
        Assert.Empty(_state.Parked());
        Assert.Contains("3", _pool.List().Select(e => e.WorkItemId));
        var waits = PoolWaiting.Classify("3", "needs an answer", null, _state.Slots().Single(s => s.WorkItemId == "3"), null, true);
        Assert.Equal(PoolWaitGroup.Pool, waits.Group);
        Assert.Equal(PoolWaitCodes.DecisionLimit, waits.Code);

        _clock.Advance(TimeSpan.FromHours(6) + TimeSpan.FromMinutes(1));
        var result = await run;

        Assert.Equal(["1", "2", "3"], result.Done.Select(d => d.WorkItemId).Order(StringComparer.Ordinal));
        Assert.Empty(result.Parked);
        Assert.Empty(_state.Parked());
        Assert.Equal(3, _state.Decisions().Count);
        Assert.DoesNotContain(_state.Decisions(), d => d.Reason.Contains("decisions in this run", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_window_holds_across_runs_and_a_held_task_and_its_dependent_stay_queued()
    {
        Add("1", "2", "3");
        _tasks.Questions["1"] = "Sort by name or by date?";
        _tasks.Questions["2"] = "Sort by name or by date?";
        _tasks.Infos["3"] = new PoolTaskInfo("Task 3", "Body of 3", ["src/3/**"], ["2"]);
        _config = _config with { Master = new PoolMasterConfig { MaxDecisions = 1, DecisionWindowHours = 6 } };
        _master.Answer = _ => new MasterAnswer(true, 1, "By name.", "Fine.", PoolCategories.Other, true);
        var seen = new HashSet<string>();
        Task<ImplementResult> Implement(string id) =>
            Task.FromResult(_tasks.Questions.ContainsKey(id) && seen.Add(id) ? Result(id, ImplementOutcome.NotReady, "needs-human") : Result(id, ImplementOutcome.Published));

        // The window opens again only after the stop time, so the run ends and leaves the held tasks queued.
        var first = await RunAsync(Implement, until: new TimeOnly(2, 0));

        Assert.Equal(["1"], first.Done.Select(d => d.WorkItemId));
        Assert.Empty(first.Parked);
        Assert.Empty(_state.Parked());
        Assert.Equal(["2", "3"], _pool.List().Select(e => e.WorkItemId));
        Assert.Contains(first.NotReached, n => n.StartsWith("2: not started, it waits for the pool master's decision window", StringComparison.Ordinal));

        // A later run inside the window does not ask the master again.
        _clock.Advance(TimeSpan.FromHours(1));
        await RunAsync(Implement, until: new TimeOnly(3, 0));
        Assert.Single(_master.Asked);
        Assert.Equal(["2", "3"], _pool.List().Select(e => e.WorkItemId));

        _clock.Advance(TimeSpan.FromHours(6));
        var last = await RunAsync(Implement);
        Assert.Equal(["2", "3"], last.Done.Select(d => d.WorkItemId));
        Assert.Empty(_state.Parked());
    }

    [Fact]
    public async Task Only_a_real_decision_counts_against_the_window()
    {
        Add("1", "2");
        _tasks.Questions["1"] = "Sort by name or by date?";
        _tasks.Questions["2"] = "Sort by name or by date?";
        _config = _config with { Master = new PoolMasterConfig { MaxDecisions = 1 } };
        // The first ask gets no answer on any try (task 745): no decision was made, so the place stays free.
        var asks = 0;
        _master.Answer = q => ++asks <= 1 + _config.OnFailure.PolicyFor(StepFailureKind.HelperFailure).Retries
            ? new MasterAnswer(false, null, string.Empty, ClaudePoolMaster.NoAnswerReason, PoolCategories.Other, false, NoAnswer: true)
            : new MasterAnswer(true, 1, "By name.", "Fine.", PoolCategories.Other, true);
        var seen = new HashSet<string>();
        await RunAsync(id => Task.FromResult(seen.Add(id) ? Result(id, ImplementOutcome.NotReady, "needs-human") : Result(id, ImplementOutcome.Published)));

        Assert.Empty(_state.MasterDecisionsSince(DateTimeOffset.MinValue));
        Assert.True(new PoolDecisionLimit(() => _config.Master, _state, _clock).HasRoom());
    }

    [Fact]
    public async Task A_task_parked_at_the_old_per_run_limit_goes_back_to_the_queue_with_its_dependent()
    {
        _state.Park("1", null, "The master already made 100 decisions in this run.", _clock.GetUtcNow().AddHours(-1));
        _state.Park("2", null, ParkTexts.DependencyFailed("1", null), _clock.GetUtcNow().AddHours(-1), ParkCode.DependencyParked);
        _state.Park("3", null, "Triage says the question is about secrets, which is always left to a person.", _clock.GetUtcNow().AddHours(-1), ParkCode.AlwaysHuman);

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Equal(["1", "2"], result.Done.Select(d => d.WorkItemId).Order(StringComparer.Ordinal));
        Assert.Equal(["3"], _state.Parked().Select(p => p.WorkItemId));
    }

    // Waits until the slot of a task shows a detail the test looks for; fails when the run ends first.
    private async Task<string> WaitForSlotAsync(string id, Func<string, bool> match, Task run)
    {
        string? found = null;
        await Wait.UntilAsync(
            () =>
            {
                if (_state.Slots().FirstOrDefault(s => s.WorkItemId == id)?.Detail is { } detail && match(detail))
                {
                    found = detail;
                    return true;
                }

                Assert.False(run.IsCompleted, "The run ended before the task waited.");
                return false;
            },
            $"task {id} to wait");
        return found!;
    }

    // ---------- pool.maxWaitingForYou ----------

    private void ParkForYou(params string[] ids)
    {
        foreach (var id in ids)
        {
            _state.Park(id, null, "failed and the retries are used up", _clock.GetUtcNow(), ParkCode.RetriesUsedUp);
        }
    }

    [Fact]
    public async Task With_maxWaitingForYou_off_tasks_are_taken_even_with_many_tasks_waiting_for_you()
    {
        ParkForYou("p1", "p2", "p3", "p4");
        Add("1", "2");
        Assert.Equal(0, _config.MaxWaitingForYou);

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Equal(["1", "2"], result.Done.Select(d => d.WorkItemId).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task At_maxWaitingForYou_no_new_task_starts_and_the_task_stays_queued_with_a_wait_text()
    {
        ParkForYou("p1", "p2");
        Add("1");
        _config = _config with { MaxWaitingForYou = 2 };
        var started = new List<string>();

        var result = await RunAsync(id => { started.Add(id); return Task.FromResult(Result(id, ImplementOutcome.Published)); });

        Assert.Empty(started);
        Assert.Empty(result.Done);
        Assert.Empty(result.Parked);
        Assert.Equal(["p1", "p2"], _state.Parked().Select(p => p.WorkItemId).Order(StringComparer.Ordinal));
        Assert.Equal(["1"], _pool.List().Select(e => e.WorkItemId));
        Assert.Contains(result.NotReached, n => n.StartsWith("1: not started, it " + PoolWaiting.ReviewLimitPrefix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Below_maxWaitingForYou_tasks_start_and_a_running_task_goes_on_when_the_limit_is_reached()
    {
        ParkForYou("p1");
        Add("1", "2");
        _config = _config with { MaxWaitingForYou = 2 };
        var gate = new TaskCompletionSource();
        var run = RunAsync(async id =>
        {
            if (id == "1")
            {
                // Task 1 is running when a second task starts to wait for a person: the limit is reached.
                _state.Park("x", null, "failed and the retries are used up", _clock.GetUtcNow(), ParkCode.RetriesUsedUp);
                await gate.Task;
            }

            return Result(id, ImplementOutcome.Published);
        });

        var held = await WaitForSlotAsync("2", d => d.StartsWith(PoolWaiting.ReviewLimitPrefix, StringComparison.Ordinal), run);
        Assert.Contains("2 task(s) wait for you (limit 2)", held, StringComparison.Ordinal);
        Assert.Equal("running", _state.Slots().Single(s => s.WorkItemId == "1").State);

        // A person clears one: the count drops below the limit and the queued task starts in the same run.
        _state.RemoveParked("x");
        gate.SetResult();
        var result = await run;

        Assert.Equal(["1", "2"], result.Done.Select(d => d.WorkItemId).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task An_answered_question_put_back_in_the_pool_stops_counting_for_you_and_the_held_task_starts()
    {
        _config = new PoolConfig { Unattended = false, Concurrency = 2, MaxWaitingForYou = 1 };
        Add("1", "2", "3");
        var gate = new TaskCompletionSource();
        var calls1 = 0;
        var run = RunAsync(async id =>
        {
            switch (id)
            {
                case "1" when Interlocked.Increment(ref calls1) == 1:
                    return Result(id, ImplementOutcome.NotReady, "needs-human");
                case "2":
                    // Task 2 keeps the run going while task 1 waits for an answer and task 3 is held.
                    await gate.Task;
                    break;
            }

            return Result(id, ImplementOutcome.Published);
        });

        await WaitForSlotAsync("3", d => d.StartsWith(PoolWaiting.ReviewLimitPrefix, StringComparison.Ordinal), run);

        // The person answers task 1, so it is back in the pool: it no longer waits for them and task 3 starts.
        Add("1");
        gate.SetResult();
        var result = await run;

        Assert.Equal(["1", "2", "3"], result.Done.Select(d => d.WorkItemId).Order(StringComparer.Ordinal));
        Assert.Empty(result.NeedsHuman);
    }

    [Fact]
    public void A_slot_with_the_review_limit_wait_text_is_a_pool_wait_that_does_not_count_for_you()
    {
        var slot = new PoolSlot("1", "waiting", PoolWaiting.ReviewLimitText(3, 3), _clock.GetUtcNow());

        var reason = PoolWaiting.Classify("1", null, null, slot, null, false);

        Assert.Equal(PoolWaitGroup.Pool, reason.Group);
        Assert.Equal(PoolWaitCodes.ReviewLimit, reason.Code);
        Assert.Equal("review-limit", reason.Code);
        Assert.Equal(0, PoolWaiting.Count([reason]).You);
    }

    [Fact]
    public void MaxWaitingForYou_defaults_to_off_and_a_negative_value_is_a_problem()
    {
        Assert.Equal(0, ConfigLoader.Parse("""{ "pool": { "unattended": true } }""").Pool.MaxWaitingForYou);
        var config = ConfigLoader.Parse("""{ "pool": { "maxWaitingForYou": 3 } }""");
        Assert.Equal(3, config.Pool.MaxWaitingForYou);
        Assert.Empty(ConfigLoader.Validate(config));
        Assert.Contains(ConfigLoader.Validate(config with { Pool = config.Pool with { MaxWaitingForYou = -1 } }), p => p.Contains("pool.maxWaitingForYou", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_unattended_mode_a_question_waits_for_a_person_as_before()
    {
        _config = new PoolConfig { Unattended = false };
        Add("1");
        _tasks.Questions["1"] = "Sort by name or by date?";
        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.NotReady, "needs-human")));

        Assert.Single(result.NeedsHuman);
        Assert.Empty(_master.Asked);
        Assert.Empty(_state.Parked());
    }

    // ---------- failures ----------

    [Fact]
    public async Task An_infrastructure_failure_pauses_the_pool_with_a_reason_and_a_retry_time()
    {
        Add("1", "2");
        var calls = 0;
        Task<ImplementResult> Implement(string id)
        {
            calls++;
            return Task.FromResult(calls == 1 ? Result(id, ImplementOutcome.Failed, "You have hit your limit") : Result(id, ImplementOutcome.Published));
        }

        var first = await RunAsync(Implement);
        Assert.NotNull(first.StoppedBecause);
        var pause = _state.CurrentPause();
        Assert.NotNull(pause);
        Assert.Contains("usage limit", pause!.Reason, StringComparison.Ordinal);
        Assert.Equal(_clock.GetUtcNow().AddMinutes(30), pause.RetryAt);
        Assert.Equal(["1", "2"], _pool.List().Select(e => e.WorkItemId));

        // Before the retry time the pool does not start anything.
        var second = await RunAsync(Implement);
        Assert.Equal(1, calls);
        Assert.Contains("paused until", second.StoppedBecause, StringComparison.Ordinal);

        _clock.Advance(TimeSpan.FromMinutes(31));
        var third = await RunAsync(Implement);
        Assert.Equal(2, third.Done.Count);
        Assert.Null(_state.CurrentPause());
    }

    [Fact]
    public async Task A_usage_limit_kind_with_neutral_text_pauses_the_pool_as_a_usage_limit()
    {
        Add("1", "2");
        var calls = 0;
        Task<ImplementResult> Implement(string id)
        {
            calls++;
            return Task.FromResult(Result(id, ImplementOutcome.Failed, "The run ended early.") with { Kind = AgentFailureKind.UsageLimit });
        }

        var first = await RunAsync(Implement);

        Assert.NotNull(first.StoppedBecause);
        var pause = _state.CurrentPause();
        Assert.NotNull(pause);
        Assert.True(pause!.IsUsageLimit);
        Assert.Equal(1, calls);
        Assert.Equal(["1", "2"], _pool.List().Select(e => e.WorkItemId));
    }

    [Fact]
    public void A_timeout_kind_with_limit_like_text_is_not_an_infrastructure_failure()
    {
        Assert.False(AgentFailure.Describe("You have hit your limit", AgentFailureKind.Timeout).Environment);
    }

    [Fact]
    public void A_null_kind_describes_a_failure_by_its_text_as_before()
    {
        Assert.True(AgentFailure.Describe("You have hit your limit").Environment);
        Assert.False(AgentFailure.Describe("compile error").Environment);
        Assert.True(AgentFailure.Describe("compile error", AgentFailureKind.Auth).SignIn);
        Assert.True(AgentFailure.Describe("whatever", AgentFailureKind.UsageLimit).Environment);
    }

    // The text Claude Code printed on 29 Nov 2026, when the pool swept its queue instead of pausing (task 569).
    private const string FiveHourLimit = "Claude Code reported an error (success, api_error): You've hit your 5-hour limit · resets 7pm (Europe/Warsaw)";

    /// <summary>7pm in Warsaw on the test day: 18:00 UTC (winter time).</summary>
    private static readonly DateTimeOffset WarsawSevenPm = new(2026, 11, 28, 18, 0, 0, TimeSpan.Zero);

    private void AssertPausedForTheLimitWithTheQueueKept(params string[] queue)
    {
        var pause = _state.CurrentPause();
        Assert.NotNull(pause);
        Assert.Equal(UsageLimit.Reason, pause!.Reason);
        Assert.True(pause.AccountProblem);
        Assert.Equal(WarsawSevenPm, pause.RetryAt);
        Assert.Empty(_state.Parked());
        Assert.Equal(queue, _pool.List().Select(e => e.WorkItemId));
    }

    [Fact]
    public async Task A_named_limit_from_the_implementer_pauses_until_its_reset_and_uses_no_retry()
    {
        Add("1", "2");
        var calls = 0;

        var result = await RunAsync(id => { calls++; return Task.FromResult(Result(id, ImplementOutcome.Failed, FiveHourLimit)); });

        Assert.NotNull(result.StoppedBecause);
        Assert.Equal(1, calls);
        Assert.Empty(_master.Asked);
        AssertPausedForTheLimitWithTheQueueKept("1", "2");
    }

    [Fact]
    public async Task A_limit_in_triage_pauses_the_pool_instead_of_parking_the_task()
    {
        Add("1", "2");
        _tasks.Untriaged.Add("1");
        _tasks.Retriage = _ => new PoolTriage(PoolTriageState.Missing, "The triage agent failed: " + FiveHourLimit);
        var implemented = 0;

        var result = await RunAsync(id => { implemented++; return Task.FromResult(Result(id, ImplementOutcome.Published)); });

        Assert.NotNull(result.StoppedBecause);
        Assert.Equal(0, implemented);
        AssertPausedForTheLimitWithTheQueueKept("1", "2");
    }

    [Fact]
    public async Task A_limit_in_the_masters_answer_pauses_the_pool_instead_of_parking_the_task()
    {
        Add("1", "2");
        _tasks.Questions["1"] = "Sort by name or by date?";
        _master.Answer = _ => new MasterAnswer(false, null, string.Empty, "The master run failed or gave no structured answer.", PoolCategories.Other, false, FiveHourLimit);

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.NotNull(result.StoppedBecause);
        Assert.Empty(_tasks.Answers);
        AssertPausedForTheLimitWithTheQueueKept("1", "2");
    }

    [Fact]
    public async Task A_limit_while_the_master_looks_at_a_failure_pauses_and_blames_no_task()
    {
        Add("1", "2");
        _master.Classify = _ => new FailureVerdict(FailureKind.Infrastructure, string.Empty, FiveHourLimit, null);

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Failed, "The tests failed.")));

        Assert.NotNull(result.StoppedBecause);
        AssertPausedForTheLimitWithTheQueueKept("1", "2");
    }

    [Fact]
    public async Task A_finding_the_agents_could_not_fix_parks_the_task_for_a_person_without_a_new_attempt()
    {
        // Task 762: the implementer could not delete a file, said so, and the pool started the same round three times.
        Add("1");
        var asked = 0;
        _master.Classify = _ => { asked++; return new FailureVerdict(FailureKind.Task, "Try again.", "task failure", null); };
        var attempts = 0;
        const string reason = "The reviewer's finding is still open and the fix round did not change the branch. Another round would repeat it, so a person decides.";

        var result = await RunAsync(id =>
        {
            attempts++;
            return Task.FromResult(Result(id, ImplementOutcome.Rejected, reason + "\nThe reviewer asked for:\n- delete the duplicate record") with { PersonReason = reason });
        });

        Assert.Equal(1, attempts);
        Assert.Equal(0, asked);
        Assert.Empty(_tasks.Retried);
        Assert.Empty(result.Done);
        var parked = Assert.Single(_state.Parked());
        Assert.Equal(ParkCodes.Name(ParkCode.FindingStands), parked.Code);
        Assert.Equal(reason, parked.Reason);
        Assert.False(ParkCodes.Of(ParkCode.FindingStands).RecheckPutsBack);
        Assert.True(ParkCodes.Of(ParkCode.FindingStands).NeedsPerson);
    }

    [Fact]
    public async Task A_published_change_of_an_answered_security_task_waits_for_a_persons_review_and_the_park_gives_that_reason()
    {
        // ADR 0307: the same hold as ADR 0258, but the change touches no path that always needs a person.
        Add("1");
        var asked = 0;
        _master.Classify = _ => { asked++; return new FailureVerdict(FailureKind.Task, "Try again.", "task failure", null); };
        var attempts = 0;
        const string link = "https://example.test/pr/1069";
        var hold = new GateFinding("security.answered-hold", "The task is about security or authentication and was made agent-ready by a person's answer or comment.");

        var result = await RunAsync(id =>
        {
            attempts++;
            return Task.FromResult(new ImplementResult(id, ImplementOutcome.Published, "The gate passed.", "autopilot/" + id, link, new GateDecision(GateOutcome.Passed, []) { Warnings = [hold] }));
        });

        Assert.Equal(1, attempts);
        Assert.Equal(0, asked);
        Assert.Empty(_tasks.Retried);
        Assert.Empty(result.Done);
        var parked = Assert.Single(_state.Parked());
        Assert.Equal(ParkCodes.Name(ParkCode.NeedsPersonReview), parked.Code);
        Assert.StartsWith(link + " waits for a person's review.", parked.Reason, StringComparison.Ordinal);
        Assert.Contains("about security or authentication", parked.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("path", parked.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_published_change_to_a_needs_person_path_waits_for_a_persons_review_with_its_pull_request_and_uses_no_retry()
    {
        // ADR 0258: the gate passed with only paths.needs-person; the draft waits for a person, it does not park as "retries are used up".
        Add("1");
        var asked = 0;
        _master.Classify = _ => { asked++; return new FailureVerdict(FailureKind.Task, "Try again.", "task failure", null); };
        var attempts = 0;
        const string link = "https://example.test/pr/1174";
        var hold = new GateFinding("paths.needs-person", "Changed files that always need a person to review: src/Autopilot.Core/Prompts/reviewer.md.");

        var result = await RunAsync(id =>
        {
            attempts++;
            return Task.FromResult(new ImplementResult(id, ImplementOutcome.Published, "The gate passed.", "autopilot/" + id, link, new GateDecision(GateOutcome.Passed, []) { Warnings = [hold] }));
        });

        Assert.Equal(1, attempts);
        Assert.Equal(0, asked);
        Assert.Empty(_tasks.Retried);
        Assert.Empty(result.Done);
        var parked = Assert.Single(_state.Parked());
        Assert.Equal(ParkCodes.Name(ParkCode.NeedsPersonReview), parked.Code);
        Assert.Contains(link, parked.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("retries are used up", parked.Reason, StringComparison.Ordinal);
        Assert.True(ParkCodes.Of(ParkCode.NeedsPersonReview).NeedsPerson);
        Assert.False(ParkCodes.Of(ParkCode.NeedsPersonReview).RecheckPutsBack);
        var wait = PoolWaiting.Classify("1", null, parked, null, null, false);
        Assert.Equal(PoolWaitGroup.You, wait.Group);
        Assert.StartsWith("waiting for your review: " + link, wait.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_published_change_whose_tests_did_not_run_waits_for_a_persons_review_and_is_not_merged()
    {
        // ADR 0336: the gate passed with a hold; the reason names the tests, not a path that always needs a person.
        Add("1");
        const string link = "https://example.test/pr/1339";
        var hold = new GateFinding(MergeGate.TestsNotRunRule, "The added tests were not run: tests/test_report.py.");

        var result = await RunAsync(id => Task.FromResult(new ImplementResult(id, ImplementOutcome.Published, "The gate passed.", "autopilot/" + id, link, new GateDecision(GateOutcome.Passed, []) { Warnings = [hold] })));

        Assert.Empty(result.Done);
        Assert.Empty(_tasks.Retried);
        var parked = Assert.Single(_state.Parked());
        Assert.Equal(ParkCodes.Name(ParkCode.NeedsPersonReview), parked.Code);
        Assert.Contains(link, parked.Reason, StringComparison.Ordinal);
        Assert.Contains("tests/test_report.py", parked.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("path that always needs a person", parked.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_pull_request_text_parks_the_task_at_once_and_uses_no_retry_and_no_master_run()
    {
        // ADR 0325: the publisher refused a secret in the text; another attempt would build the same text.
        Add("1");
        var asked = 0;
        _master.Classify = _ => { asked++; return new FailureVerdict(FailureKind.Task, "Try again.", "task failure", null); };
        var attempts = 0;
        const string reason = "The pull request body holds a GitHub token, so nothing was published. Take the secret out of the task text.";

        var result = await RunAsync(id =>
        {
            attempts++;
            // The pipeline builds this result from the publisher's refusal.
            return Task.FromResult(ImplementResult.PublishFailed(id, new PublishResult(false, string.Empty, reason, Refused: true), "autopilot/" + id, null, new GateDecision(GateOutcome.Passed, [])));
        });

        Assert.Equal(1, attempts);
        Assert.Equal(0, asked);
        Assert.Empty(_tasks.Retried);
        Assert.Empty(result.Done);
        var parked = Assert.Single(_state.Parked());
        Assert.Equal(ParkCodes.Name(ParkCode.PublishRefused), parked.Code);
        Assert.Equal(reason, parked.Reason);
        Assert.True(ParkCodes.Of(ParkCode.PublishRefused).NeedsPerson);
        Assert.False(ParkCodes.Of(ParkCode.PublishRefused).RecheckPutsBack);
        Assert.StartsWith("the pull request text holds a secret", PoolWaiting.Classify("1", null, parked, null, null, false).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_finding_the_implementer_says_it_cannot_fix_parks_the_task_as_a_question_with_its_reason()
    {
        // ADR 0237: the rerun changed nothing and the implementer gave its reason.
        Add("1");
        var attempts = 0;
        const string reason = "The implementer cannot do what the reviewer asked. Open finding: fill in the sections. The implementer's reason: no web access";

        var result = await RunAsync(id =>
        {
            attempts++;
            return Task.FromResult(Result(id, ImplementOutcome.Rejected, reason) with { QuestionReason = reason });
        });

        Assert.Equal(1, attempts);
        Assert.Empty(_tasks.Retried);
        Assert.Empty(result.Done);
        var parked = Assert.Single(_state.Parked());
        Assert.Equal(ParkCodes.Name(ParkCode.CannotFix), parked.Code);
        Assert.Equal(reason, parked.Reason);
        Assert.Equal(PoolWaitCodes.Question, ParkCodes.Of(ParkCode.CannotFix).WaitCode);
        Assert.False(ParkCodes.Of(ParkCode.CannotFix).RecheckPutsBack);
    }

    [Fact]
    public async Task A_failed_task_is_tried_once_more_with_the_masters_notes_and_then_parked()
    {
        Add("1", "2");
        _master.Classify = _ => new FailureVerdict(FailureKind.Task, "Mind the null case.", "The tests failed on a null.", null);
        var attempts = new Dictionary<string, int>();
        Task<ImplementResult> Implement(string id)
        {
            attempts[id] = attempts.GetValueOrDefault(id) + 1;
            return Task.FromResult(id == "1" && attempts[id] == 2 || id == "2" && attempts[id] == 1
                ? Result(id, ImplementOutcome.Published)
                : Result(id, ImplementOutcome.Failed, "tests failed"));
        }

        var result = await RunAsync(Implement);
        Assert.Equal(2, attempts["1"]);
        Assert.Equal(["1", "2"], result.Done.Select(d => d.WorkItemId).Order());
        Assert.Equal(["1"], _tasks.Retried);
        Assert.Contains(_tasks.Answers, a => a.Text.Contains("Notes for the next attempt (pool master): Mind the null case.", StringComparison.Ordinal));
        Assert.Equal(DecisionKinds.Failure, Assert.Single(_state.Decisions()).Kind);

        // A second failure is parked, not tried a third time.
        Add("3");
        var always = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Rejected, "gate said no")));
        Assert.Empty(always.Done);
        Assert.Equal("3", Assert.Single(_state.Parked()).WorkItemId);
    }

    // Task 222: each kind of failure has its own retry policy.
    private static ImplementResult Rejected(string id, string ruleId) =>
        Result(id, ImplementOutcome.Rejected, "gate said no") with { Decision = new GateDecision(GateOutcome.Rejected, [new GateFinding(ruleId, "It failed.")]) };

    [Fact]
    public async Task A_test_failure_is_tried_again_as_often_as_its_row_says_and_every_retry_resumes_from_the_kept_attempt()
    {
        Add("1");
        _config = _config with { OnFailure = new PoolFailureConfig { Steps = new Dictionary<string, StepRetryPolicy> { ["testFailure"] = new() { Retries = 2 } } } };
        var calls = 0;

        var result = await RunAsync(id => { calls++; return Task.FromResult(Rejected(id, "tests.pass")); });

        Assert.Equal(3, calls);
        Assert.Empty(result.Done);
        Assert.Equal("1", Assert.Single(_state.Parked()).WorkItemId);
        // Each retry goes through the task's retry preparation, which keeps the attempt's branch and checkpoint.
        Assert.Equal(["1", "1"], _tasks.Retried);
    }

    [Fact]
    public async Task Other_failures_keep_the_default_of_one_retry_while_a_test_failure_row_is_set()
    {
        Add("1");
        _config = _config with { OnFailure = new PoolFailureConfig { Steps = new Dictionary<string, StepRetryPolicy> { ["testFailure"] = new() { Retries = 3 } } } };
        var calls = 0;

        await RunAsync(id => { calls++; return Task.FromResult(Rejected(id, "paths.protected")); });

        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task A_failed_goal_check_is_not_tried_again_by_default_and_a_row_can_allow_it()
    {
        Add("1");
        var calls = 0;
        await RunAsync(id => { calls++; return Task.FromResult(Rejected(id, "goalcheck.failed")); });
        Assert.Equal(1, calls);
        Assert.Equal("1", Assert.Single(_state.Parked()).WorkItemId);

        _state.Unpark("1");
        Add("1");
        _config = _config with { OnFailure = new PoolFailureConfig { Steps = new Dictionary<string, StepRetryPolicy> { ["goalCheck"] = new() { Retries = 1 } } } };
        calls = 0;
        await RunAsync(id => { calls++; return Task.FromResult(Rejected(id, "goalcheck.failed")); });
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task The_wait_after_a_network_failure_comes_from_its_row()
    {
        Add("1");
        _config = _config with { OnFailure = new PoolFailureConfig { Steps = new Dictionary<string, StepRetryPolicy> { ["network"] = new() { WaitMinutes = 10 } } } };
        _master.Classify = _ => new FailureVerdict(FailureKind.Infrastructure, string.Empty, "The network is down.", null);

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Failed, "could not reach the host")));

        Assert.Equal(_clock.GetUtcNow().AddMinutes(10), _state.CurrentPause()!.RetryAt);
        // An infrastructure pause that is not a host failure also says that nothing starts the pool again (ADR 0309).
        Assert.EndsWith(PoolRunner.NothingRestartsText, result.StoppedBecause, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_timeout_row_of_zero_makes_the_first_timeout_an_ordinary_failure()
    {
        Add("1");
        _config = _config with { OnFailure = new PoolFailureConfig { Steps = new Dictionary<string, StepRetryPolicy> { ["timeout"] = new() { Retries = 0 } } } };
        _master.Classify = _ => new FailureVerdict(FailureKind.Task, "Try again.", "It timed out.", null);
        var timeout = "The implementer run failed: " + AgentTimeout.Message(TimeSpan.FromMinutes(60));

        await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Failed, timeout)));

        // No free continuation: the master was asked at once, and the failure used the agent-failure retry.
        Assert.NotEmpty(_state.Decisions());
        Assert.Equal("1", Assert.Single(_state.Parked()).WorkItemId);
    }

    // ---------- a failed helper run (task 745) ----------

    private static MasterAnswer NoAnswer() =>
        new(false, null, string.Empty, ClaudePoolMaster.NoAnswerReason, PoolCategories.Other, false, "exit code 1", NoAnswer: true);

    private static FailureVerdict NoVerdict() => new(FailureKind.Helper, string.Empty, ClaudePoolMaster.NoAnswerReason, null);

    [Fact]
    public async Task A_master_that_gives_no_answer_once_is_asked_again_and_its_second_answer_counts()
    {
        Add("1");
        _tasks.Questions["1"] = "Sort by name or by date?";
        var calls = 0;
        _master.Answer = _ => ++calls == 1
            ? NoAnswer()
            : new MasterAnswer(true, null, "By name.", "Names are what people look for.", PoolCategories.Other, true);

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Equal("1", Assert.Single(result.Done).WorkItemId);
        Assert.Equal(2, calls);
        Assert.Contains(_tasks.Answers, a => a.Id == "1" && a.Text.Contains("By name.", StringComparison.Ordinal));
        Assert.Equal([TimeSpan.FromSeconds(30)], _waits);
        Assert.Null(_state.CurrentPause());
        Assert.Equal(0, _state.HelperPauses("1"));
    }

    [Fact]
    public async Task A_failure_the_master_could_not_look_at_once_keeps_the_tasks_retry_and_follows_the_second_verdict()
    {
        Add("1");
        var classified = 0;
        _master.Classify = _ => ++classified == 1
            ? NoVerdict()
            : new FailureVerdict(FailureKind.Task, "Mind the null case.", "The tests failed on a null.", null);
        var attempts = 0;

        var result = await RunAsync(id => Task.FromResult(++attempts == 1 ? Result(id, ImplementOutcome.Failed, "The tests failed.") : Result(id, ImplementOutcome.Published)));

        // One retry is configured: the master's empty run did not use it, so the second verdict could.
        Assert.Equal("1", Assert.Single(result.Done).WorkItemId);
        Assert.Equal(2, attempts);
        Assert.Equal(2, classified);
        var decision = Assert.Single(_state.Decisions(), d => d.Kind == DecisionKinds.Failure);
        Assert.Equal(nameof(FailureKind.Task), decision.Answer);
        Assert.Equal("The tests failed on a null.", decision.Reason);
        Assert.Contains(_tasks.Answers, a => a.Text.Contains("Mind the null case.", StringComparison.Ordinal));
        Assert.Equal([TimeSpan.FromSeconds(30)], _waits);
    }

    [Fact]
    public async Task A_master_that_gives_no_answer_on_every_try_pauses_the_pool_and_blames_no_task()
    {
        Add("1", "2");
        _master.Classify = _ => NoVerdict();

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Failed, "The tests failed.")));

        Assert.NotNull(result.StoppedBecause);
        var pause = _state.CurrentPause();
        Assert.NotNull(pause);
        Assert.Contains("gave no answer", pause!.Reason, StringComparison.Ordinal);
        Assert.Equal(_clock.GetUtcNow().AddMinutes(30), pause.RetryAt);
        Assert.Equal(0, _state.Failures("1"));
        Assert.Empty(_state.Parked());
        Assert.DoesNotContain(_state.Decisions(), d => d.Kind == DecisionKinds.Failure);
        Assert.Equal(["1", "2"], _pool.List().Select(e => e.WorkItemId));
        Assert.Equal(1, _state.HelperPauses("1"));
        Assert.Equal([TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)], _waits);
    }

    [Fact]
    public async Task Past_the_cap_of_free_pauses_a_master_without_an_answer_parks_the_task_for_the_recheck()
    {
        _config = _config with { OnFailure = _config.OnFailure with { MaxHelperPauses = 1 } };
        Add("1");
        _tasks.Questions["1"] = "Sort by name or by date?";
        _master.Answer = _ => NoAnswer();
        _state.CountHelperPause("1"); // an earlier run already paused once for this task

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        var parked = Assert.Single(_state.Parked());
        Assert.Equal(ParkCodes.Name(ParkCode.HelperFailed), parked.Code);
        Assert.Equal(PoolParkedRecheck.Cause.Infrastructure, PoolParkedRecheck.Classify(parked, [], []));
        Assert.Null(_state.CurrentPause());
        Assert.Equal(0, _state.HelperPauses("1"));
        Assert.Equal(0, _state.Failures("1"));
        Assert.Empty(result.Done);
    }

    [Fact]
    public void The_free_kinds_have_their_own_rows_and_defaults()
    {
        var defaults = new PoolFailureConfig();
        Assert.Equal(new ResolvedStepPolicy(2, 30), defaults.PolicyFor(StepFailureKind.HelperFailure));
        Assert.Equal(new ResolvedStepPolicy(2, 30), defaults.PolicyFor(StepFailureKind.TransientLock));
        Assert.Equal(3, defaults.MaxHelperPauses);
        Assert.Equal(1, defaults.HighestRetries());

        var config = ConfigLoader.Parse("""{ "pool": { "onFailure": { "maxHelperPauses": 5, "steps": { "helperFailure": { "retries": 1, "waitMinutes": 10 }, "transientLock": { "retries": 3 } } } } }""");
        Assert.Empty(ConfigLoader.Validate(config));
        Assert.Equal(new ResolvedStepPolicy(1, 10), config.Pool.OnFailure.PolicyFor(StepFailureKind.HelperFailure));
        Assert.Equal(3, config.Pool.OnFailure.PolicyFor(StepFailureKind.TransientLock).Retries);
        Assert.Equal(5, config.Pool.OnFailure.MaxHelperPauses);
        Assert.Equal(1, config.Pool.OnFailure.HighestRetries());

        var wrong = ConfigLoader.Parse("""{ "pool": { "onFailure": { "maxHelperPauses": 11 } } }""");
        Assert.Contains(ConfigLoader.Validate(wrong), p => p.Contains("maxHelperPauses", StringComparison.Ordinal));
    }

    [Fact]
    public void The_retry_table_is_read_from_the_file_and_checked()
    {
        var config = ConfigLoader.Parse("""{ "pool": { "onFailure": { "retries": 1, "steps": { "testFailure": { "retries": 2 }, "network": { "waitMinutes": 5 } } } } }""");
        Assert.Empty(ConfigLoader.Validate(config));
        var failure = config.Pool.OnFailure;
        Assert.Equal(new ResolvedStepPolicy(2, 30), failure.PolicyFor(StepFailureKind.TestFailure));
        Assert.Equal(new ResolvedStepPolicy(1, 5), failure.PolicyFor(StepFailureKind.Network));
        Assert.Equal(new ResolvedStepPolicy(0, 30), failure.PolicyFor(StepFailureKind.GoalCheck));
        Assert.Equal(new ResolvedStepPolicy(1, 30), failure.PolicyFor(StepFailureKind.AgentFailure));
        Assert.Equal(2, failure.HighestRetries());

        string[] Problems(string steps) => [.. ConfigLoader.Validate(ConfigLoader.Parse($$"""{ "pool": { "onFailure": { "steps": {{steps}} } } }"""))];
        Assert.Contains(Problems("""{ "gossip": {} }"""), p => p.Contains("unknown kind \"gossip\"", StringComparison.Ordinal));
        Assert.Contains(Problems("""{ "agentFailure": { "retries": 4 } }"""), p => p.Contains("agentFailure.retries", StringComparison.Ordinal));
        Assert.Contains(Problems("""{ "network": { "waitMinutes": 0 } }"""), p => p.Contains("network.waitMinutes", StringComparison.Ordinal));
    }

    [Fact]
    public void A_failed_run_is_sorted_into_its_kind()
    {
        Assert.Equal(StepFailureKind.UsageLimit, StepFailures.Classify(Result("1", ImplementOutcome.Failed, "You have hit your limit")));
        Assert.Equal(StepFailureKind.Timeout, StepFailures.Classify(Result("1", ImplementOutcome.Failed, AgentTimeout.Message(TimeSpan.FromMinutes(60)))));
        Assert.Equal(StepFailureKind.GoalCheck, StepFailures.Classify(Rejected("1", "goalcheck.failed")));
        Assert.Equal(StepFailureKind.TestFailure, StepFailures.Classify(Rejected("1", "greentest.failed")));
        Assert.Equal(StepFailureKind.AgentFailure, StepFailures.Classify(Rejected("1", "paths.protected")));
        Assert.Equal(StepFailureKind.AgentFailure, StepFailures.Classify(Result("1", ImplementOutcome.Failed, "boom")));
    }

    // Task 637: a run that ran out of its time is not a failure the first time; the next attempt continues the not finished work.
    [Fact]
    public async Task The_first_timeout_of_a_task_continues_on_the_next_attempt_without_using_a_retry_and_a_second_one_counts()
    {
        Add("1", "2");
        _master.Classify = _ => new FailureVerdict(FailureKind.Task, "Try again.", "It timed out.", null);
        var timeout = "The implementer run failed: " + AgentTimeout.Message(TimeSpan.FromMinutes(60));
        var attempts = new Dictionary<string, int>();
        Task<ImplementResult> Implement(string id)
        {
            attempts[id] = attempts.GetValueOrDefault(id) + 1;
            return Task.FromResult(id == "1" && attempts[id] == 1 ? Result(id, ImplementOutcome.Failed, timeout) : Result(id, ImplementOutcome.Published));
        }

        var result = await RunAsync(Implement);

        Assert.Equal(2, attempts["1"]);
        Assert.Equal(["1", "2"], result.Done.Select(d => d.WorkItemId).Order());
        Assert.Equal(["1"], _tasks.Retried);
        Assert.Contains(_tasks.Answers, a => a.Text.Contains("ran out of its time", StringComparison.Ordinal));
        // No retry was used up and the master was not asked.
        Assert.Equal(0, _state.Failures("1"));
        Assert.Empty(_state.Decisions());
    }

    [Fact]
    public async Task A_second_timeout_of_the_same_task_is_a_failure_like_any_other()
    {
        Add("1");
        _master.Classify = _ => new FailureVerdict(FailureKind.Task, "Try again.", "It timed out.", null);
        var timeout = "The implementer run failed: " + AgentTimeout.Message(TimeSpan.FromMinutes(60));
        var calls = 0;

        var result = await RunAsync(id => { calls++; return Task.FromResult(Result(id, ImplementOutcome.Failed, timeout)); });

        // One free continuation, then the master's retry, then parked.
        Assert.Equal(3, calls);
        Assert.Empty(result.Done);
        Assert.Equal("1", Assert.Single(_state.Parked()).WorkItemId);
    }

    [Fact]
    public async Task A_failure_counted_by_an_earlier_pool_run_uses_up_the_retry_so_a_restart_gives_no_fresh_ones()
    {
        Add("1");
        _master.Classify = _ => new FailureVerdict(FailureKind.Task, "Try again.", "The gate said no.", null);
        _state.SetFailures("1", 1, _clock.GetUtcNow()); // the pool was restarted after the first failure
        var calls = 0;

        var result = await RunAsync(id => { calls++; return Task.FromResult(Result(id, ImplementOutcome.Rejected, "gate said no")); });

        Assert.Equal(1, calls);
        Assert.Empty(result.Done);
        Assert.Equal("1", Assert.Single(_state.Parked()).WorkItemId);
        Assert.Empty(_tasks.Retried);
    }

    [Fact]
    public async Task A_retry_is_counted_in_the_workspace_and_forgotten_when_the_task_is_merged_or_put_back()
    {
        Add("1");
        _master.Classify = _ => new FailureVerdict(FailureKind.Task, "Try again.", "The tests failed.", null);
        var calls = 0;

        await RunAsync(id => Task.FromResult(++calls == 1 ? Result(id, ImplementOutcome.Failed, "tests failed") : Result(id, ImplementOutcome.Published)));

        Assert.Equal(2, calls);
        Assert.Equal(0, _state.Failures("1"));
        _state.SetFailures("2", 1, _clock.GetUtcNow());
        _state.Park("2", null, "Gave up.", _clock.GetUtcNow());
        Assert.True(_state.Unpark("2"));
        Assert.Equal(0, _state.Failures("2"));
    }

    [Fact]
    public async Task A_suspected_defect_in_autopilot_creates_a_bug_task_and_parks_the_original()
    {
        Add("1", "2");
        _master.Classify = _ => new FailureVerdict(FailureKind.AutopilotDefect, string.Empty, "A crash inside the pipeline, not in the task.", "Pipeline crashes on empty triage");

        var result = await RunAsync(id => Task.FromResult(id == "1" ? Result(id, ImplementOutcome.Failed, "NullReferenceException at Autopilot.Core.Pipeline") : Result(id, ImplementOutcome.Published)));

        Assert.Equal(["Pipeline crashes on empty triage"], _tasks.Bugs);
        Assert.Single(result.Bugs);
        Assert.Equal("1", Assert.Single(_state.Parked()).WorkItemId);
        Assert.Equal(["2"], result.Done.Select(d => d.WorkItemId));
        Assert.Contains("Bugs found in Autopilot (1)", File.ReadAllText(result.ReportPath!), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failure_the_master_calls_infrastructure_pauses_the_pool()
    {
        Add("1", "2");
        _master.Classify = _ => new FailureVerdict(FailureKind.Infrastructure, string.Empty, "The network is down.", null);
        var calls = 0;

        var result = await RunAsync(id => { calls++; return Task.FromResult(Result(id, ImplementOutcome.Failed, "could not reach the host")); });

        Assert.Equal(1, calls);
        Assert.NotNull(_state.CurrentPause());
        Assert.Contains("network", result.StoppedBecause, StringComparison.Ordinal);
        Assert.Equal(2, _pool.List().Count);
    }

    [Fact]
    public async Task A_task_that_does_not_pass_build_and_tests_on_the_integration_branch_is_parked()
    {
        Add("1", "2");
        _tasks.Integrate = r => r.WorkItemId == "1" ? new IntegrationResult(false, "Build failed after merging task 1.") : new IntegrationResult(true, "Merged.");

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Equal(["2"], result.Done.Select(d => d.WorkItemId));
        Assert.Contains("Build failed", Assert.Single(_state.Parked()).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_check_after_the_merge_records_a_verify_failed_link_and_an_undone_merge_a_merge_undone_link()
    {
        Add("1", "2", "3");
        _tasks.Integrate = r => r.WorkItemId switch
        {
            "1" => new IntegrationResult(false, $"{IntegrationService.VerifyFailedPrefix} 1 into integration/x; the merge was undone. Failed Foo.Bar"),
            "2" => new IntegrationResult(false, "Task 2 conflicts with the integration branch; the merge was undone."),
            "3" => new IntegrationResult(false, $"{IntegrationService.VerifyFailedPrefix} 3 into integration/x; the merge was undone. The worktree is locked."),
            _ => new IntegrationResult(true, "Merged."),
        };

        await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        using var connection = _workspace.Open();
        var links = Db.Query(connection, r => (r.GetString(0), r.GetString(1)), "SELECT work_item_id, kind FROM regression_links ORDER BY work_item_id");
        Assert.Contains(("1", "verify-failed"), links);
        Assert.Contains(("2", "merge-undone"), links);
        Assert.Contains(("3", "verify-failed"), links);
        Assert.Equal(3, links.Count);
    }

    // ---------- budget and stop time ----------

    [Fact]
    public async Task The_agent_run_budget_stops_the_pool()
    {
        Add("1", "2", "3");
        _config = _config with { Budget = new PoolBudgetConfig { MaxAgentRuns = 2 } };

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Equal(2, result.Done.Count);
        Assert.Contains("budget of 2 agent runs", result.StoppedBecause, StringComparison.Ordinal);
        Assert.Equal(["3"], _pool.List().Select(e => e.WorkItemId));
        Assert.Contains("not started", Assert.Single(result.NotReached), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Usage_at_the_limit_stops_the_pool_before_the_first_task()
    {
        Add("1");
        var calls = 0;
        var result = await RunAsync(id => { calls++; return Task.FromResult(Result(id, ImplementOutcome.Published)); }, usage: () => 83);

        Assert.Equal(0, calls);
        Assert.Contains("usage is 83%", result.StoppedBecause, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_agents_share_one_budget()
    {
        Add("1", "2");
        _config = _config with { Concurrency = 2, Budget = new PoolBudgetConfig { MaxAgentRuns = 1 } };
        var calls = 0;

        var result = await RunAsync(async id => { Interlocked.Increment(ref calls); await Task.Yield(); return Result(id, ImplementOutcome.Published); });

        Assert.Equal(1, calls);
        Assert.Single(result.Done);
        Assert.Single(_pool.List());
        Assert.Contains("budget", result.StoppedBecause, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_task_starts_after_the_stop_time()
    {
        Add("1", "2", "3");
        var calls = 0;
        _clock.Advance(TimeSpan.FromMinutes(-1) + TimeSpan.FromHours(4) + TimeSpan.FromMinutes(-2)); // 04:57 on the fake day

        var result = await RunAsync(id => { calls++; _clock.Advance(TimeSpan.FromMinutes(2)); return Task.FromResult(Result(id, ImplementOutcome.Published)); },
            until: new TimeOnly(5, 0));

        Assert.Equal(2, calls); // 04:57 and 04:59 start, 05:01 does not
        Assert.Contains("stop time 05:00", result.StoppedBecause, StringComparison.Ordinal);
        Assert.Equal(["3"], _pool.List().Select(e => e.WorkItemId));
    }

    // ---------- concurrency ----------

    private sealed class Peak
    {
        private int _now;
        public int Max { get; private set; }

        public List<string> Log { get; } = [];

        private readonly TaskCompletionSource _together = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>When set, a task waits until this many tasks run at once; a pool that runs them one by one fails with the wait's message.</summary>
        public int WaitForTogether { get; init; }

        /// <summary>Without <see cref="WaitForTogether"/>: what a task waits for before it ends.</summary>
        public Func<string, Task> Hold { get; init; } = _ => Task.CompletedTask;

        public async Task<ImplementResult> RunAsync(string id)
        {
            lock (Log)
            {
                Log.Add("start " + id);
                Max = Math.Max(Max, ++_now);
                if (WaitForTogether > 0 && _now >= WaitForTogether)
                {
                    _together.TrySetResult();
                }
            }

            if (WaitForTogether > 0)
            {
                await Wait.ForAsync(_together.Task, "the tasks to run at the same time");
            }
            else
            {
                await Hold(id);
            }

            lock (Log) { Log.Add("end " + id); _now--; }
            return Result(id, ImplementOutcome.Published);
        }
    }

    [Fact]
    public async Task With_two_agents_tasks_with_different_paths_run_together()
    {
        Add("1", "2");
        _config = new PoolConfig { Concurrency = 2 };
        _tasks.Infos["1"] = new PoolTaskInfo("One", string.Empty, ["src/a/**"], []);
        _tasks.Infos["2"] = new PoolTaskInfo("Two", string.Empty, ["src/b/**", "tests/b/**"], []);
        var peak = new Peak { WaitForTogether = 2 };

        var result = await RunAsync(id => peak.RunAsync(id));

        Assert.Equal(2, result.Done.Count);
        Assert.Equal(2, peak.Max);
        Assert.Empty(_state.Slots());
    }

    [Fact]
    public async Task With_two_agents_tasks_that_share_a_path_or_a_dependency_run_one_after_the_other()
    {
        Add("1", "2", "3");
        _config = new PoolConfig { Concurrency = 2, Overlap = PoolOverlapModes.Strict };
        _tasks.Infos["1"] = new PoolTaskInfo("One", string.Empty, ["src/shared/**"], []);
        _tasks.Infos["2"] = new PoolTaskInfo("Two", string.Empty, ["src/shared/Part/*.cs"], []);
        _tasks.Infos["3"] = new PoolTaskInfo("Three", string.Empty, ["docs/**"], ["2"]);
        // A task ends only once the pool has given every other task still in the queue a waiting slot, so a task that
        // was wrongly started next to it would be seen.
        var ended = 0;
        var peak = new Peak
        {
            Hold = async _ =>
            {
                await WaitAsync(() => _state.Slots().Count(s => s.State == "waiting") == 2 - Volatile.Read(ref ended));
                Interlocked.Increment(ref ended);
            },
        };

        var result = await RunAsync(id => peak.RunAsync(id));

        Assert.Equal(3, result.Done.Count);
        Assert.Equal(1, peak.Max);
        Assert.Equal(["start 1", "end 1", "start 2", "end 2", "start 3", "end 3"], peak.Log);
    }

    [Fact]
    public async Task A_task_waits_for_its_dependency_and_is_parked_when_that_one_fails()
    {
        Add("1", "2");
        _config = new PoolConfig { Concurrency = 2, Unattended = false };
        _tasks.Infos["2"] = new PoolTaskInfo("Two", string.Empty, ["docs/**"], ["1"]);
        var calls = new List<string>();

        var result = await RunAsync(id => { lock (calls) { calls.Add(id); } return Task.FromResult(Result(id, ImplementOutcome.Rejected, "gate said no")); });

        Assert.Equal(["1"], calls);
        Assert.Single(result.Rejected);
        // Task 1133: the rejected task itself is now listed too, for a person, next to the dependent behind it.
        Assert.Equal(["1", "2"], _state.Parked().Select(p => p.WorkItemId).Order());
        Assert.Equal(ParkCodes.Name(ParkCode.Rejected), Assert.Single(_state.Parked(), p => p.WorkItemId == "1").Code);
        Assert.Equal("2", Assert.Single(_state.Parked(), p => p.WorkItemId != "1").WorkItemId);
    }

    [Fact]
    public async Task The_slider_can_be_raised_while_the_pool_runs()
    {
        Add("1", "2", "3");
        _config = new PoolConfig { Concurrency = 1 };
        var started = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
        var release = new TaskCompletionSource();
        var peak = 0;
        var now = 0;

        var run = RunAsync(async id =>
        {
            started[id] = true;
            peak = Math.Max(peak, Interlocked.Increment(ref now));
            await release.Task;
            Interlocked.Decrement(ref now);
            return Result(id, ImplementOutcome.Published);
        });

        await WaitAsync(() => started.ContainsKey("1"));
        Assert.False(started.ContainsKey("2")); // one agent: the others wait
        Assert.Contains(_state.Slots(), s => s.WorkItemId == "2" && s.State == "waiting" && s.Detail!.Contains("slot", StringComparison.Ordinal));

        _config = new PoolConfig { Concurrency = 3 };
        await WaitAsync(() => started.ContainsKey("2") && started.ContainsKey("3"));
        release.SetResult();
        var result = await run;

        Assert.Equal(3, peak);
        Assert.Equal(3, result.Done.Count);
    }

    [Fact]
    public async Task The_status_names_the_task_that_holds_a_waiting_task_back()
    {
        Add("1", "2");
        _config = new PoolConfig { Concurrency = 2, Overlap = PoolOverlapModes.Strict };
        _tasks.Infos["1"] = new PoolTaskInfo("One", string.Empty, ["src/x/**"], []);
        _tasks.Infos["2"] = new PoolTaskInfo("Two", string.Empty, ["src/x/y.cs"], []);
        var release = new TaskCompletionSource();
        var run = RunAsync(async id => { await release.Task; return Result(id, ImplementOutcome.Published); });

        await WaitAsync(() => _state.Slots().Any(s => s.WorkItemId == "2"));
        var slots = _state.Slots();
        Assert.Contains(slots, s => s.WorkItemId == "1" && s.State == "running");
        Assert.Contains(slots, s => s.WorkItemId == "2" && s.State == "waiting" && s.Detail == "shares files with task 1 (src/x/y.cs and src/x/** cover the same files)");
        release.SetResult();
        await run;
    }

    private static Task WaitAsync(Func<bool> condition) => Wait.UntilAsync(condition, "the pool to reach the state the test needs");

    // ---------- locks, hints, decisions ----------

    [Fact]
    public void One_task_cannot_be_locked_twice_but_two_tasks_can()
    {
        var alive = true;
        var first = new TaskRunLock(_workspace, _ => alive, () => 100);
        var second = new TaskRunLock(_workspace, _ => alive, () => 200);

        using var held = first.Acquire("demo", "1", "pool run");
        using var other = second.Acquire("demo", "2", "pool run");
        Assert.Throws<TaskLockHeldException>(() => second.Acquire("demo", "1", "pool run"));
        Assert.Equal(100, second.Holder("demo", "1")?.Pid);

        alive = false;
        using var stale = second.Acquire("demo", "1", "pool run");
    }

    [Fact]
    public async Task A_task_locked_by_another_process_is_skipped()
    {
        Add("1");
        using var held = new TaskRunLock(_workspace, _ => true, () => 777).Acquire("demo", "1", "another pool");
        var calls = 0;
        var runner = new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            (id, _) => { calls++; return Task.FromResult(Result(id, ImplementOutcome.Published)); },
            new PoolRunOptions { Config = () => _config, TaskLock = new TaskRunLock(_workspace, _ => true, () => 1), Clock = _clock });

        var result = await runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        Assert.Equal(0, calls);
        Assert.Contains("already being worked on", Assert.Single(result.NotReached), StringComparison.Ordinal);
        Assert.Single(_pool.List());
    }

    [Fact]
    public void Writable_paths_overlap_when_one_folder_contains_the_other()
    {
        Assert.True(PathOverlap.Overlaps(["src/a/**"], ["src/a/b/*.cs"]));
        Assert.True(PathOverlap.Overlaps(["**"], ["docs/x.md"]));
        Assert.True(PathOverlap.Overlaps(["src/**"], ["src/a/**"]));
        Assert.False(PathOverlap.Overlaps(["src/a/**"], ["src/b/**"]));
        Assert.False(PathOverlap.Overlaps(["src/a/x.cs"], ["src/a/y.cs"]));
        Assert.True(PathOverlap.Overlaps(["docs/**", "src/a/**"], ["src/a/z.cs"]));
    }

    [Fact]
    public void Task_text_gives_paths_and_labels_give_dependencies()
    {
        Assert.Equal(["src/Billing/**", "tests/Billing.Tests/**"], PoolTaskHints.PathsFrom("Do it.\nPaths: src/Billing/**, `tests/Billing.Tests/**`\nMore."));
        Assert.Empty(PoolTaskHints.PathsFrom("No hints here."));
        Assert.Equal(["12", "7"], PoolTaskHints.DependenciesFrom(["bug", "depends-on:12", "depends-on-7"]));
    }

    [Fact]
    public void A_decision_can_be_undone_once_and_the_answer_leaves_the_task_text()
    {
        var decision = _state.AddDecision("5", DecisionKinds.Answer, "Which?", "option 1", "Easy to change.", "other", _clock.GetUtcNow());
        Assert.Equal(0, _state.RevertedCount());
        Assert.True(_state.Revert(decision.Id, _clock.GetUtcNow()));
        Assert.False(_state.Revert(decision.Id, _clock.GetUtcNow()));
        Assert.Equal(1, _state.RevertedCount());
        Assert.NotNull(_state.Decision(decision.Id)!.RevertedAt);

        var body = "Make it faster.\n\nAnswer: option 1 (pool master) By name.\nReason: Easy to change.\n\nAnswer: use the cache (a person)";
        Assert.Equal("Make it faster.\n\n\nAnswer: use the cache (a person)", MasterGuard.RetractAnswers(body));
    }

    [Fact]
    public void Parked_tasks_and_the_pause_are_kept_per_project()
    {
        _state.Park("1", "paid", "Costs money.", _clock.GetUtcNow());
        _state.Pause("No network.", null, _clock.GetUtcNow());
        var other = new PoolStateStore(_workspace, "other");
        Assert.Empty(other.Parked());
        Assert.Null(other.CurrentPause());
        Assert.Single(_state.Parked());
        Assert.True(_state.Unpark("1"));
        Assert.True(_state.Resume());
    }

    [Fact]
    public void A_person_pause_has_no_retry_time_is_idempotent_and_resume_removes_it()
    {
        Assert.True(_state.PauseByPerson(_clock.GetUtcNow()));
        Assert.False(_state.PauseByPerson(_clock.GetUtcNow().AddHours(1)));

        var pause = _state.CurrentPause()!;
        Assert.Equal("Paused by a person", pause.Reason);
        Assert.Null(pause.RetryAt);
        Assert.Equal(_clock.GetUtcNow(), pause.CreatedAt);
        Assert.True(PoolStateStore.IsPersonPause(pause));

        _state.Pause("Budget used up. x", _clock.GetUtcNow().AddHours(2), _clock.GetUtcNow()); // does not replace a person pause
        Assert.Equal("Paused by a person", _state.CurrentPause()!.Reason);

        Assert.True(_state.Resume());
        Assert.Null(_state.CurrentPause());
    }

    [Fact]
    public void A_person_pause_does_not_overwrite_a_budget_pause_and_keeps_its_retry_time()
    {
        var retry = _clock.GetUtcNow().AddHours(3);
        _state.Pause("Budget used up, resets at x.", retry, _clock.GetUtcNow());

        Assert.False(_state.PauseByPerson(_clock.GetUtcNow()));

        var pause = _state.CurrentPause()!;
        Assert.StartsWith("Budget used up", pause.Reason, StringComparison.Ordinal);
        Assert.Equal(retry, pause.RetryAt);
    }

    [Fact]
    public async Task A_run_with_a_person_pause_starts_no_task_and_keeps_the_pause_and_the_queue()
    {
        Add("1", "2");
        _state.PauseByPerson(_clock.GetUtcNow());
        _clock.Advance(TimeSpan.FromDays(3)); // no expiry by time
        var calls = 0;

        var result = await RunAsync(id => { calls++; return Task.FromResult(Result(id, ImplementOutcome.Published)); });

        Assert.Equal(0, calls);
        Assert.Contains("paused by a person", result.StoppedBecause, StringComparison.Ordinal);
        Assert.Equal("Paused by a person", _state.CurrentPause()!.Reason);
        Assert.Equal(2, _pool.List().Count);
    }

    [Fact]
    public async Task A_pause_set_while_the_run_goes_lets_the_started_task_finish_and_starts_no_other()
    {
        Add("1", "2");
        var started = new List<string>();

        var result = await RunAsync(id =>
        {
            started.Add(id);
            _state.PauseByPerson(_clock.GetUtcNow()); // a person pauses while task 1 works
            return Task.FromResult(Result(id, ImplementOutcome.Published));
        });

        Assert.Equal(["1"], started);
        Assert.Single(result.Done); // the started task finished normally
        Assert.Contains("paused by a person", result.StoppedBecause, StringComparison.Ordinal);
        Assert.Equal(["2"], _pool.List().Select(e => e.WorkItemId));
        Assert.NotNull(_state.CurrentPause());
    }

    [Fact]
    public async Task Resume_lifts_a_person_pause_and_the_next_run_starts_tasks()
    {
        Add("1");
        _state.PauseByPerson(_clock.GetUtcNow());
        Assert.True(_state.Resume());

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Single(result.Done);
        Assert.Null(result.StoppedBecause);
    }

    [Fact]
    public void Pruning_deletes_parked_entries_of_tasks_that_are_not_open_any_more()
    {
        _state.Park("1", "paid", "Closed since.", _clock.GetUtcNow());
        _state.Park("2", "paid", "Still open.", _clock.GetUtcNow());
        var other = new PoolStateStore(_workspace, "other");
        other.Park("1", null, "Other project.", _clock.GetUtcNow());

        var removed = _state.PruneParked(new HashSet<string>(["2"], StringComparer.Ordinal));

        Assert.Equal(["1"], removed);
        Assert.Equal(["2"], _state.Parked().Select(p => p.WorkItemId));
        Assert.Single(other.Parked());
        Assert.Empty(_state.PruneParked(new HashSet<string>(["2"], StringComparer.Ordinal)));
    }

    [Fact]
    public void The_masters_answer_is_read_from_the_model_output_and_checked_in_code()
    {
        var answer = new MasterAnswer(true, 1, "x", "y", "secrets", true);
        Assert.NotNull(MasterGuard.ParkReason(answer, PoolCategories.All));
        Assert.Null(MasterGuard.ParkReason(answer with { Category = "other" }, PoolCategories.All));
        Assert.Null(MasterGuard.ParkReason(answer, []));
        Assert.Null(JsonSerializer.Deserialize<string?>("null"));
    }

    // ---------- schedule ----------

    private ScheduleService NewSchedule(IScheduler scheduler) => new(_workspace, "demo", scheduler, _clock);

    [Fact]
    public async Task A_dated_one_time_schedule_is_planned_without_installing_and_rejects_the_past()
    {
        var scheduler = new FakeSchedulerForTests();
        var service = NewSchedule(scheduler);

        var plan = service.Plan(new ScheduleRequest("2026-11-28 02:00", Until: "06:00", Limit: 5, Unattended: true), "autopilot --project demo");
        Assert.Equal("2026-11-28", plan.Date);
        Assert.Equal(ScheduleRepeats.None, plan.Repeat);
        Assert.Contains("--limit 5", plan.Command, StringComparison.Ordinal);
        Assert.Contains("--unattended", plan.Command, StringComparison.Ordinal);
        Assert.Contains("--until 06:00", plan.Command, StringComparison.Ordinal);
        Assert.Contains("--only-on 2026-11-28", plan.Command, StringComparison.Ordinal);
        Assert.Contains("on 2026-11-28 at 02:00", plan.ToString(), StringComparison.Ordinal);
        Assert.Empty(scheduler.Jobs);

        Assert.Throws<WorkspaceException>(() => service.Plan(new ScheduleRequest("2026-11-27 02:00"), "x"));
        Assert.Throws<WorkspaceException>(() => service.Plan(new ScheduleRequest("2026-13-01 02:00"), "x"));
        Assert.Throws<WorkspaceException>(() => service.Plan(new ScheduleRequest("02:00", "none"), "x"));
        Assert.Throws<WorkspaceException>(() => service.Plan(new ScheduleRequest("02:00", "fortnightly"), "x"));
        Assert.Throws<WorkspaceException>(() => service.Plan(new ScheduleRequest("02:00", Until: "late"), "x"));

        var note = await service.SetAsync(plan, CancellationToken.None);
        Assert.Null(note);
        Assert.Equal(["autopilot-demo", "autopilot-demo-catchup"], scheduler.Jobs.Keys.Order());
        Assert.True(scheduler.Jobs["autopilot-demo-catchup"].OnLogon);
        Assert.EndsWith("schedule catch-up", scheduler.Jobs["autopilot-demo-catchup"].Command, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missed_run_is_caught_up_until_its_stop_time_and_not_started_twice()
    {
        var scheduler = new FakeSchedulerForTests();
        var service = NewSchedule(scheduler);
        var plan = service.Plan(new ScheduleRequest("2026-11-28 02:00", Until: "06:00"), "autopilot");
        await service.SetAsync(plan, CancellationToken.None);

        Assert.Null(await service.MissedAsync(CancellationToken.None)); // 01:00, not due yet
        _clock.Advance(TimeSpan.FromHours(2)); // 03:00, the computer was off at 02:00
        Assert.NotNull(await service.MissedAsync(CancellationToken.None));

        service.MarkStarted();
        Assert.Null(await service.MissedAsync(CancellationToken.None));
        Assert.NotNull((await service.ShowAsync(CancellationToken.None))!.LastStartedAt);
    }

    [Fact]
    public async Task A_missed_run_after_the_stop_time_is_not_caught_up()
    {
        var service = NewSchedule(new FakeSchedulerForTests());
        await service.SetAsync(service.Plan(new ScheduleRequest("2026-11-28 02:00", Until: "06:00"), "autopilot"), CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(6)); // 07:00
        Assert.Null(await service.MissedAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_repeating_schedule_finds_the_next_start_and_the_last_missed_one()
    {
        var scheduler = new FakeSchedulerForTests();
        var service = NewSchedule(scheduler);
        var plan = service.Plan(new ScheduleRequest("02:00", "mon,wed,fri"), "autopilot");
        Assert.Equal("mon,wed,fri", plan.Repeat);
        await service.SetAsync(plan, CancellationToken.None);

        // 2026-11-28 is a Saturday; the last start was Friday the 27th, the next is Monday the 30th.
        var next = ScheduleRules.NextRun(plan, _clock.GetUtcNow(), TimeZoneInfo.Utc);
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 2, 0, 0, TimeSpan.Zero), next);
        Assert.Equal(new DateTimeOffset(2026, 11, 27, 2, 0, 0, TimeSpan.Zero), ScheduleRules.LastStart(plan, _clock.GetUtcNow(), TimeZoneInfo.Utc));
        Assert.Equal(next, (await service.ShowAsync(CancellationToken.None))!.Next);

        var weekdays = service.Plan(new ScheduleRequest("02:00", "weekdays"), "autopilot");
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 2, 0, 0, TimeSpan.Zero), ScheduleRules.NextRun(weekdays, _clock.GetUtcNow(), TimeZoneInfo.Utc));
        var daily = service.Plan(new ScheduleRequest("02:00"), "autopilot");
        Assert.Equal(ScheduleRepeats.Daily, daily.Repeat);
        Assert.Equal(new DateTimeOffset(2026, 11, 28, 2, 0, 0, TimeSpan.Zero), ScheduleRules.NextRun(daily, _clock.GetUtcNow(), TimeZoneInfo.Utc));
    }

    [Fact]
    public async Task The_catch_up_job_failing_to_install_does_not_fail_the_schedule()
    {
        var scheduler = new FakeSchedulerForTests { RefuseLogon = true };
        var service = NewSchedule(scheduler);
        var note = await service.SetAsync(service.Plan(new ScheduleRequest("2026-11-28 02:00"), "autopilot"), CancellationToken.None);
        Assert.Contains("catch-up", note, StringComparison.Ordinal);
        Assert.True((await service.ShowAsync(CancellationToken.None))!.InstalledInOs);
        Assert.True(await service.RemoveAsync(CancellationToken.None));
        Assert.Empty(scheduler.Jobs);
    }

    [Fact]
    public async Task Windows_gets_a_weekly_trigger_for_chosen_days_and_a_logon_trigger_for_catch_up()
    {
        var calls = new List<string[]>();
        var scheduler = new WindowsTaskScheduler((args, _) =>
        {
            calls.Add([.. args]);
            return Task.FromResult(new Autopilot.Core.Process.ProcessResult(0, string.Empty, string.Empty, string.Empty, false, TimeSpan.Zero));
        });

        await scheduler.InstallAsync(new ScheduledJob("autopilot-demo", "02:30", "run") { Repeat = "mon,fri" }, CancellationToken.None);
        await scheduler.InstallAsync(new ScheduledJob("autopilot-demo-catchup", "02:30", "catch") { OnLogon = true }, CancellationToken.None);

        Assert.Equal(["/Create", "/TN", "autopilot-demo", "/TR", "run", "/SC", "WEEKLY", "/D", "MON,FRI", "/ST", "02:30", "/F"], calls[0]);
        // Task 1119: the logon job is no longer `/SC ONLOGON` (needs elevation) but a per-user task XML.
        // The temp file name is random, so the call is compared in two exact parts around it.
        Assert.Equal(6, calls[1].Length);
        Assert.Equal(["/Create", "/TN", "autopilot-demo-catchup", "/XML"], calls[1][..4]);
        Assert.EndsWith(".xml", calls[1][4], StringComparison.OrdinalIgnoreCase);
        Assert.Equal("/F", calls[1][5]);
    }

    [Fact]
    public async Task Windows_creates_the_catch_up_job_from_a_per_user_xml_and_deletes_the_file()
    {
        string[]? call = null;
        string? xml = null;
        string? file = null;
        var scheduler = new WindowsTaskScheduler((args, _) =>
        {
            call = [.. args];
            file = args[Array.IndexOf(call, "/XML") + 1];
            xml = File.ReadAllText(file);
            return Task.FromResult(new Autopilot.Core.Process.ProcessResult(0, string.Empty, string.Empty, string.Empty, false, TimeSpan.Zero));
        });

        await scheduler.InstallAsync(new ScheduledJob("autopilot-demo-catchup", "02:30", "\"C:\\Program Files\\autopilot.exe\" --project demo schedule catch-up") { OnLogon = true }, CancellationToken.None);

        Assert.Equal(["/Create", "/TN", "autopilot-demo-catchup", "/XML", file!, "/F"], call!);
        Assert.Contains("<LogonTrigger>", xml, StringComparison.Ordinal);
        Assert.Contains("<UserId>" + Environment.UserDomainName + "\\" + Environment.UserName + "</UserId>", xml, StringComparison.Ordinal);
        Assert.Contains("<LogonType>InteractiveToken</LogonType>", xml, StringComparison.Ordinal);
        Assert.Contains("<RunLevel>LeastPrivilege</RunLevel>", xml, StringComparison.Ordinal);
        Assert.Contains("<Command>&quot;C:\\Program Files\\autopilot.exe&quot;</Command>", xml, StringComparison.Ordinal);
        Assert.Contains("<Arguments>--project demo schedule catch-up</Arguments>", xml, StringComparison.Ordinal);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task A_refused_windows_catch_up_names_the_elevated_command_and_still_deletes_the_file()
    {
        string? file = null;
        var scheduler = new WindowsTaskScheduler((args, _) =>
        {
            var at = Array.IndexOf([.. args], "/XML");
            if (at < 0)
            {
                return Task.FromResult(new Autopilot.Core.Process.ProcessResult(0, string.Empty, string.Empty, string.Empty, false, TimeSpan.Zero));
            }

            file = args[at + 1];
            return Task.FromResult(new Autopilot.Core.Process.ProcessResult(1, string.Empty, "ERROR: Access is denied.", string.Empty, false, TimeSpan.Zero));
        });
        var service = NewSchedule(scheduler);

        var note = await service.SetAsync(service.Plan(new ScheduleRequest("2026-11-28 02:00"), "autopilot --project demo"), CancellationToken.None);

        Assert.Contains("from an elevated prompt: schtasks /Create /TN \"autopilot-demo-catchup\"", note, StringComparison.Ordinal);
        Assert.Contains("/SC ONLOGON", note, StringComparison.Ordinal);
        Assert.Contains("autopilot schedule catch-up", note, StringComparison.Ordinal);
        Assert.NotNull(file);
        Assert.False(File.Exists(file));
    }

    private sealed class FakeSchedulerForTests : IScheduler
    {
        public Dictionary<string, ScheduledJob> Jobs { get; } = [];

        public bool RefuseLogon { get; init; }

        public string Description => "a fake scheduler";

        public Task InstallAsync(ScheduledJob job, CancellationToken ct)
        {
            if (RefuseLogon && job.OnLogon)
            {
                throw new WorkspaceException("Access is denied.");
            }

            Jobs[job.Name] = job;
            return Task.CompletedTask;
        }

        public Task<bool> RemoveAsync(string name, CancellationToken ct) => Task.FromResult(Jobs.Remove(name));

        public Task<bool> ExistsAsync(string name, CancellationToken ct) => Task.FromResult(Jobs.ContainsKey(name));
    }
}
