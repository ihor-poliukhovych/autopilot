using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Prompts;
using Autopilot.Core.Review;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>
/// Task signals (task 791, ADR 0054): the self-check looks at every running task and writes a pool event when one
/// looks stuck. Every test here builds the self-check from stores, a clock and a folder only: there is no agent runner
/// and no pool master anywhere, so a check cannot call a model.
/// </summary>
public sealed class TaskSignalTests : IDisposable
{
    private const string Run = "run1";
    private const string Task762 = "762";
    private const string HeadA = "aaaaaaaaaaaa1111111111111111111111111111";
    private const string HeadB = "bbbbbbbbbbbb2222222222222222222222222222";
    private const string AdrFile = "docs/adr/0047-a-scheduled-run-may-call-the-autopilot-cli-of-its-own-project.md";
    private static readonly string Resources = Path.Combine(AppContext.BaseDirectory, "Pool", "Resources", "task-762");

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly PoolRunEventStore _events;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero));
    private PoolConfig _config = new() { Concurrency = 2, Master = new PoolMasterConfig { AnswerHumanQuestions = true }, Budget = new PoolBudgetConfig { TaskRuns = null, TaskHours = null } };
    private readonly PoolSelfCheck _check;

    public TaskSignalTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
        _events = new PoolRunEventStore(_workspace, "demo");
        _check = new PoolSelfCheck(_state, _events, _pool, () => _config, _clock, runFolder: Folder);
        Assert.Null(_check.Tick(Run));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private string Folder(string id) => Path.Combine(_temp, "runs", id);

    private IReadOnlyList<TaskSignal> Signals() => TaskSignal.Since(_events, DateTimeOffset.MinValue);

    /// <summary>Moves to the next due time and runs the check; returns the signals it wrote.</summary>
    private IReadOnlyList<TaskSignal> Check()
    {
        _clock.Advance(TimeSpan.FromMinutes(_config.SelfCheckMinutes));
        _check.Tick(Run);
        return _check.TakeSignals();
    }

    private void Start(string id, string? stage = null)
    {
        _pool.Add(id);
        _state.SetSlot(id, "running", "slot 1", _clock.GetUtcNow(), stage);
    }

    private void Checkpoint(string id, string? head, int round, ReviewResult? review = null, SelfReview? selfReview = null, string? gatedHead = null) =>
        new RunCheckpoint("hash") { ImplementedHead = head, ReviewRound = round, Review = review, SelfReview = selfReview, GatedHead = gatedHead }
            .SaveAsync(Folder(id)).GetAwaiter().GetResult();

    private void Round(string id, int round, ReviewResult review) =>
        ReviewRoundHistory.AppendAsync(Folder(id), round, review).GetAwaiter().GetResult();

    private static ReviewResult Changes(params string[] findings) => new(ReviewVerdict.RequestChanges, findings);

    private static JsonElement Output(string file) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(Resources, file))).RootElement.GetProperty("structured_output").Clone();

    private static AgentRunResult AgentRun(string file) => new(true, string.Empty, Output(file), 1, TokenUsage.Zero, TimeSpan.Zero, "m", null);

    private static ReviewResult ReviewOf(string file)
    {
        Assert.True(OutputParser.TryParseReview(AgentRun(file), out var review, out var error), error);
        return review!;
    }

    private static SelfReview SelfReviewOf(string file)
    {
        Assert.True(OutputParser.TryParseSelfReview(AgentRun(file), out var review, out var error), error);
        return review!;
    }

    // ---------- (a) the same finding on an unchanged head ----------

    [Fact]
    public void Replaying_task_762_gives_the_same_finding_signal_after_the_second_review_round_and_not_before()
    {
        // The run folder as the pipeline wrote it, step by step, from the stored agent output of runs 27 to 33.
        Directory.CreateDirectory(Folder(Task762));
        File.Copy(Path.Combine(Resources, "runs.jsonl"), Path.Combine(Folder(Task762), "runs.jsonl"));
        Start(Task762, PoolStages.Review(1));

        // Run 27, implementer: "I made no change in this round". The head is the one of run 26.
        Checkpoint(Task762, HeadA, 1, selfReview: SelfReviewOf("27-implementer.json"));
        Assert.Empty(Check());

        // Run 28, reviewer round 1: request-changes, the leftover ADR file.
        Round(Task762, 1, ReviewOf("28-reviewer.json"));
        Assert.Empty(Check());

        // Run 29, implementer: "I did not fix the finding". No commit, so the head stays.
        Checkpoint(Task762, HeadA, 2, selfReview: SelfReviewOf("29-implementer.json"));
        Assert.Empty(Check());

        // Run 30, reviewer round 2: the same file again, in other words.
        Round(Task762, 2, ReviewOf("30-reviewer.json"));
        var signal = Assert.Single(Check());

        Assert.Equal(Task762, signal.TaskId);
        Assert.Equal(TaskSignalKinds.SameFinding, signal.Kind);
        Assert.Equal(SelfCheckVerdicts.Problem, signal.Verdict);
        Assert.Equal(HeadA, signal.Head);
        Assert.Contains(signal.Facts, f => f.Contains(AdrFile, StringComparison.Ordinal) && f.Contains("2 rounds on the same head", StringComparison.Ordinal));
        Assert.Contains(signal.Facts, f => f.Contains("I did not fix the finding", StringComparison.Ordinal));
        Assert.Contains(signal.Facts, f => f.Contains("8 agent runs so far", StringComparison.Ordinal));
        Assert.Contains(Path.Combine(Folder(Task762), ReviewRoundHistory.FileName), signal.Evidence);
        Assert.Contains(Path.Combine(Folder(Task762), RunCheckpoint.FileName), signal.Evidence);

        // It is a pool event of the task, and it reads back as it was written.
        var stored = Assert.Single(_events.OfKind(PoolRunEvent.TaskSignal));
        Assert.Equal(Task762, stored.TaskId);
        var read = TaskSignal.Parse(stored)!;
        Assert.Equal(signal, read with { Facts = signal.Facts, Evidence = signal.Evidence });
        Assert.Equal(signal.Facts, read.Facts);
        Assert.Equal(signal.Evidence, read.Evidence);

        // Runs 31 to 33: a new commit, and the reviewer approves. No second signal.
        Checkpoint(Task762, HeadB, 1);
        Assert.Empty(Check());
        Round(Task762, 1, ReviewOf("33-reviewer.json"));
        Assert.Empty(Check());
        Assert.Single(Signals());
    }

    [Fact]
    public void One_signal_per_task_kind_and_head_and_a_new_one_only_after_the_head_changed()
    {
        Start("7");
        Checkpoint("7", HeadA, 1);
        Round("7", 1, Changes("src/A.cs:10: The value is never checked."));
        Assert.Empty(Check());
        Checkpoint("7", HeadA, 2);
        Round("7", 2, Changes("src/A.cs:14: Still no check of the value."));
        Assert.Single(Check());

        // A third round on the same head, and more checks: nothing new.
        Checkpoint("7", HeadA, 3);
        Round("7", 3, Changes("src/A.cs:14: The value is still not checked."));
        Assert.Empty(Check());
        Assert.Empty(Check());
        Assert.Single(Signals());

        // The implementer commits; the finding of the old head does not count for the new one.
        Checkpoint("7", HeadB, 4);
        Round("7", 4, Changes("src/A.cs:20: The check is there, but it is inverted."));
        Assert.Empty(Check());

        // The same finding again on the new head: one more signal, for that head.
        Checkpoint("7", HeadB, 5);
        Round("7", 5, Changes("src/A.cs:20: The check is still inverted."));
        var second = Assert.Single(Check());
        Assert.Equal(HeadB, second.Head);
        Assert.Equal([HeadA, HeadB], Signals().Select(s => s.Head));
    }

    [Fact]
    public void A_signal_written_by_an_earlier_pool_run_is_not_written_again()
    {
        Start("7");
        Checkpoint("7", HeadA, 1);
        Round("7", 1, Changes("src/A.cs:10: The value is never checked."));
        Check();
        Checkpoint("7", HeadA, 2);
        Round("7", 2, Changes("src/A.cs:10: The value is never checked."));
        Assert.Single(Check());

        // A new pool run has a new self-check with no memory; the stored event is what stops a repeat.
        var restarted = new PoolSelfCheck(_state, _events, _pool, () => _config, _clock, runFolder: Folder);
        restarted.Tick("run2");
        Checkpoint("7", HeadA, 3);
        Round("7", 3, Changes("src/A.cs:10: The value is never checked."));
        _clock.Advance(TimeSpan.FromMinutes(_config.SelfCheckMinutes));
        restarted.Tick("run2");
        Checkpoint("7", HeadA, 4);
        Round("7", 4, Changes("src/A.cs:10: The value is never checked."));
        _clock.Advance(TimeSpan.FromMinutes(_config.SelfCheckMinutes));
        restarted.Tick("run2");

        Assert.Empty(restarted.TakeSignals());
        Assert.Single(Signals());
    }

    [Fact]
    public void Different_findings_in_two_rounds_on_one_head_are_no_signal()
    {
        Start("7");
        Checkpoint("7", HeadA, 1);
        Round("7", 1, Changes("src/A.cs:10: The value is never checked."));
        Check();
        Checkpoint("7", HeadA, 2);
        Round("7", 2, Changes("src/B.cs:3: The name is misspelled."));

        Assert.Empty(Check());
    }

    [Fact]
    public void The_same_gate_finding_twice_on_one_head_is_a_same_finding_signal()
    {
        Start("7", PoolStages.Approve);
        Checkpoint("7", HeadA, 1, new ReviewResult(ReviewVerdict.Approve, []));
        Assert.Empty(Check());

        Gate("7", passed: false, at: _clock.GetUtcNow(), "tests.pass");
        Assert.Empty(Check());
        Gate("7", passed: false, at: _clock.GetUtcNow(), "tests.pass", "tests.count");
        var signal = Assert.Single(Check());

        Assert.Equal(TaskSignalKinds.SameFinding, signal.Kind);
        Assert.Contains(signal.Facts, f => f.Contains("the gate finding tests.pass came 2 times", StringComparison.Ordinal));
        Assert.DoesNotContain(signal.Facts, f => f.Contains("tests.count", StringComparison.Ordinal));
    }

    // ---------- (b) the gate without the reviewer's approval ----------

    [Fact]
    public void A_finished_review_that_is_not_approve_gives_a_gate_signal_as_a_warning_once_per_head()
    {
        Start("7", PoolStages.Review(2));
        Checkpoint("7", HeadA, 2);
        Assert.Empty(Check());

        // The review loop ended without an approval: the gate is next.
        Checkpoint("7", HeadA, 2, Changes("src/A.cs:10: The value is never checked."));
        var signal = Assert.Single(Check());
        Assert.Equal(TaskSignalKinds.GateWithoutApprove, signal.Kind);
        Assert.Equal(SelfCheckVerdicts.Warning, signal.Verdict);
        Assert.Contains("the gate is next", signal.Facts);

        _state.SetStage("7", PoolStages.Approve, null, _clock.GetUtcNow());
        Assert.Empty(Check());

        // An approved head gives none.
        Checkpoint("7", HeadB, 1, new ReviewResult(ReviewVerdict.Approve, []));
        Assert.Empty(Check());
    }

    // ---------- (c) no new commit ----------

    [Fact]
    public void No_new_commit_for_the_configured_hours_is_a_warning_and_a_new_commit_starts_the_time_again()
    {
        _config = _config with { SelfCheckMinutes = 60 };
        Start("7");
        Checkpoint("7", HeadA, 1);

        Assert.Empty(Check());
        Assert.Empty(Check());
        var signal = Assert.Single(Check());
        Assert.Equal(TaskSignalKinds.NoCommit, signal.Kind);
        Assert.Equal(SelfCheckVerdicts.Warning, signal.Verdict);
        Assert.Contains(signal.Facts, f => f.Contains("no new commit after aaaaaaaaaaaa for 3 h 0 min", StringComparison.Ordinal));
        Assert.Empty(Check());

        Checkpoint("7", HeadB, 1);
        Assert.Empty(Check());
        Assert.Empty(Check());
        Assert.Empty(Check());
        Assert.Equal(HeadB, Assert.Single(Check()).Head);
    }

    [Fact]
    public void A_wait_for_a_test_slot_is_not_time_without_a_commit()
    {
        _config = _config with { SelfCheckMinutes = 60 };
        Start("7");
        Checkpoint("7", HeadA, 1);
        var start = _clock.GetUtcNow();

        // Two hours that are over, then one that goes on.
        _state.AddTaskWait("7", start, TimeSpan.FromHours(2));
        Assert.Empty(Check());
        Assert.Empty(Check());
        _state.SetStep("7", new Autopilot.Core.Facts.GateStepNote(Autopilot.Core.Facts.GateTestSlots.StepName, _clock.GetUtcNow(), 0));
        Assert.Empty(Check());
        Assert.Empty(Check());

        _state.SetStep("7", null);
        Assert.Equal(TaskSignalKinds.NoCommit, Assert.Single(Check()).Kind);
    }

    [Fact]
    public void The_hours_are_a_pool_setting_with_the_default_3_and_less_than_1_is_refused()
    {
        Assert.Equal(3, new PoolConfig().TaskSignalNoCommitHours);
        Assert.Equal(5, ConfigLoader.Parse("""{ "pool": { "taskSignalNoCommitHours": 5 } }""").Pool.TaskSignalNoCommitHours);
        Assert.Contains(ConfigLoader.Validate(ConfigLoader.Parse("""{ "pool": { "taskSignalNoCommitHours": 0 } }""")),
            p => p.Contains("pool.taskSignalNoCommitHours is 0", StringComparison.Ordinal));

        _config = _config with { SelfCheckMinutes = 60, TaskSignalNoCommitHours = 1 };
        Start("7");
        Checkpoint("7", HeadA, 1);
        Assert.Equal(TaskSignalKinds.NoCommit, Assert.Single(Check()).Kind);
    }

    // ---------- (d) half of the budget ----------

    [Fact]
    public void More_than_half_of_the_run_budget_without_a_passed_gate_is_a_warning_and_a_passed_gate_is_none()
    {
        _config = _config with { Budget = new PoolBudgetConfig { TaskRuns = 4, TaskHours = null } };
        Start("7");
        Start("8");
        Checkpoint("7", HeadA, 1);
        Checkpoint("8", HeadA, 1, gatedHead: HeadA);
        foreach (var id in new[] { "7", "8" })
        {
            _state.CountAgentRun(id, "implement", _clock.GetUtcNow());
            _state.CountAgentRun(id, "retry", _clock.GetUtcNow());
        }

        Assert.Empty(Check());

        _state.CountAgentRun("7", "retry", _clock.GetUtcNow());
        _state.CountAgentRun("8", "retry", _clock.GetUtcNow());
        var signal = Assert.Single(Check());
        Assert.Equal("7", signal.TaskId);
        Assert.Equal(TaskSignalKinds.BudgetHalf, signal.Kind);
        Assert.Equal(SelfCheckVerdicts.Warning, signal.Verdict);
        Assert.Contains(signal.Facts, f => f.Contains("3 of 4 runs", StringComparison.Ordinal));
    }

    // ---------- the self-check around it ----------

    [Fact]
    public void With_autopilot_mode_off_the_signal_is_still_written_and_no_self_check_event_is()
    {
        _config = _config with { Master = new PoolMasterConfig() };
        Start("7");
        Checkpoint("7", HeadA, 1);
        Round("7", 1, Changes("src/A.cs:10: The value is never checked."));
        Check();
        Checkpoint("7", HeadA, 2);
        Round("7", 2, Changes("src/A.cs:10: The value is never checked."));

        Assert.Equal(TaskSignalKinds.SameFinding, Assert.Single(Check()).Kind);
        Assert.Empty(_events.OfKind(PoolRunEvent.SelfCheck));
        Assert.Null(_check.NextAt);
    }

    [Fact]
    public void A_check_writes_its_signal_and_changes_nothing_else()
    {
        Start("7");
        Checkpoint("7", HeadA, 1);
        Round("7", 1, Changes("src/A.cs:10: The value is never checked."));
        Check();
        Checkpoint("7", HeadA, 2);
        Round("7", 2, Changes("src/A.cs:10: The value is never checked."));
        var files = Directory.GetFiles(Folder("7")).ToDictionary(f => f, File.ReadAllText);

        Assert.Single(Check());

        Assert.Equal(["7"], _pool.List().Select(e => e.WorkItemId));
        Assert.Empty(_state.Parked());
        Assert.Empty(_state.Decisions());
        Assert.Empty(_state.Notes("7"));
        Assert.Equal("running", Assert.Single(_state.Slots()).State);
        Assert.Equal(files, Directory.GetFiles(Folder("7")).ToDictionary(f => f, File.ReadAllText));
    }

    [Fact]
    public void A_task_that_is_not_running_or_has_no_run_folder_gets_no_signal()
    {
        _pool.Add("5");
        _state.SetSlot("5", "waiting", "all 2 slot(s) are busy", _clock.GetUtcNow());
        Checkpoint("5", HeadA, 2, Changes("src/A.cs:10: The value is never checked."));
        Start("6");

        Assert.Empty(Check());
        Assert.Empty(Signals());
    }

    private void Gate(string id, bool passed, DateTimeOffset at, params string[] rules)
    {
        Directory.CreateDirectory(Folder(id));
        var path = Path.Combine(Folder(id), "gate.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            outcome = passed ? "passed" : "rejected",
            findings = rules.Select(r => new { ruleId = r, message = "x" }),
        }));
        File.SetLastWriteTimeUtc(path, at.UtcDateTime);
    }
}
