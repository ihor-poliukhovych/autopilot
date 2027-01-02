using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>The pool master reviews the Inbox questions of tasks outside the pool, on a click (#843).</summary>
public sealed class PoolMasterReviewTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolStateStore _state;
    private readonly PoolService _pool;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeMaster _master = new();
    private readonly FakeTasks _tasks = new();
    private readonly TriageStore _triage;
    private readonly List<WorkItemListEntry> _entries = [];
    private PoolConfig _config = new();

    public PoolMasterReviewTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _state = new PoolStateStore(_workspace, "demo");
        _pool = new PoolService(_workspace, "demo");
        _triage = new TriageStore(Path.Combine(_temp, "repo"));
        _master.Answer = _ => new MasterAnswer(true, 1, "Option one.", "Easy to undo.", PoolCategories.Other, true);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private void Ask(string id, int minutesAgo)
    {
        _tasks.State[id] = new PoolTriage(PoolTriageState.NeedsHuman, "Which one?") { Options = ["First", "Second"], Recommended = 1 };
        var summary = new TriageSummary("needs-human", "low", "Which one?", _clock.GetUtcNow().AddMinutes(-minutesAgo), false, ["First", "Second"], 1);
        _entries.Add(new WorkItemListEntry(id, "Task " + id, null, null, null, summary, null, false, null, []));
    }

    private PoolMasterReview Review() =>
        new(new PoolRunOptions { Config = () => _config, Master = _master, Tasks = _tasks, State = _state, Clock = _clock, Wait = (_, _) => Task.CompletedTask },
            _ => Task.FromResult<IReadOnlyList<WorkItemListEntry>>([.. _entries]),
            entries => new MasterReviewScope(entries.Select(e => e.Id).ToHashSet(), new HashSet<string>(), new Dictionary<string, IReadOnlySet<DateTimeOffset>>(), _ => true, _ => false, _ => false) { ChangedAfter = (entry, after) => _changedAt?.Invoke(entry, after) },
            _triage);

    private Func<WorkItemListEntry, DateTimeOffset, DateTimeOffset?>? _changedAt;

    // Triage ran again after the master's answer and still says needs-human.
    private void TriagedAgain(string id)
    {
        _clock.Advance(TimeSpan.FromMinutes(1));
        var at = _entries.FindIndex(e => e.Id == id);
        _entries[at] = _entries[at] with { Triage = _entries[at].Triage! with { TriagedAt = _clock.GetUtcNow() } };
        _clock.Advance(TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task A_question_the_master_has_never_seen_is_still_reviewed_as_today()
    {
        Ask("1217", 20);
        var result = await Review().RunAsync(null, null, null, CancellationToken.None, arrivals: true);
        Assert.Equal(1, result.Answered);
        Assert.Single(_state.Decisions());
    }

    [Fact]
    public async Task After_a_master_answer_that_triage_still_marks_needs_human_the_arrivals_review_does_not_answer_the_same_task_again()
    {
        Ask("1216", 20);
        var first = await Review().RunAsync(null, null, null, CancellationToken.None, arrivals: true);
        Assert.Equal(1, first.Answered);

        // Task 1216: triage says needs-human again after the answer; the next ticks do not answer.
        TriagedAgain("1216");
        for (var tick = 0; tick < 3; tick++)
        {
            var again = await Review().RunAsync(null, null, null, CancellationToken.None, arrivals: true);
            Assert.Equal(0, again.Answered);
            _clock.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.Single(_state.Decisions());
        var note = Assert.Single(_state.Review().Notes());
        Assert.Equal(MasterReviewOutcomes.LeftToYou, note.Outcome);
        Assert.Contains("stopped", note.Reason, StringComparison.Ordinal);
        Assert.Contains("You:", note.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_change_of_the_task_text_or_a_comment_by_a_person_makes_the_question_new_for_the_master_again_and_the_limit_holds()
    {
        Ask("1216", 20);
        Assert.Equal(1, (await Review().RunAsync(null, null, null, CancellationToken.None, arrivals: true)).Answered);
        TriagedAgain("1216");
        Assert.Equal(0, (await Review().RunAsync(null, null, null, CancellationToken.None, arrivals: true)).Answered);

        // A comment by a person (the change hook reports a change after the master's answer).
        _clock.Advance(TimeSpan.FromMinutes(1));
        _changedAt = (_, _) => _clock.GetUtcNow();
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, (await Review().RunAsync(null, null, null, CancellationToken.None, arrivals: true)).Answered);
        TriagedAgain("1216");
        Assert.Equal(1, (await Review().RunAsync(null, null, null, CancellationToken.None, arrivals: true)).Answered);
        TriagedAgain("1216");

        // The limit holds even though the task changes after every answer.
        Assert.Equal(0,(await Review().RunAsync(null, null, null, CancellationToken.None, arrivals: true)).Answered);
        Assert.Equal(MasterArrival.MaxAnswersPerQuestion, _state.Decisions().Count(d => d.WorkItemId == "1216"));
    }

    [Fact]
    public async Task A_safe_question_is_answered_and_triaged_again_and_an_always_ask_one_stays_with_its_reason()
    {
        Ask("1", 20);
        Ask("2", 10);
        _tasks.Infos["2"] = new PoolTaskInfo("Task 2", "Body", ["src/2/**"], [], PoolCategories.Paid);

        var result = await Review().RunAsync(null, null, null, CancellationToken.None);

        Assert.Equal(1, result.Answered);
        Assert.Equal(1, result.Left);
        var decision = Assert.Single(_state.Decisions());
        Assert.Equal("1", decision.WorkItemId);
        Assert.True(decision.OutsidePool);
        Assert.Contains(_tasks.Answers, a => a.Id == "1");
        Assert.DoesNotContain(_tasks.Answers, a => a.Id == "2");
        Assert.Equal(["1"], _tasks.Triaged);
        Assert.Equal(["1"], _master.Asked);
        var note = Assert.Single(_state.Review().Notes());
        Assert.Equal("2", note.WorkItemId);
        Assert.Equal(MasterReviewOutcomes.LeftToYou, note.Outcome);
        Assert.Contains("paid", note.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("#2 left to you: " + note.Reason, result.Lines.Last().ToString());
        Assert.Empty(_pool.List());
        Assert.Empty(_state.Parked());
        Assert.False(_state.Review().Current()!.Running);
    }

    [Fact]
    public async Task A_question_about_a_site_stays_with_a_person_and_the_review_trusts_nothing()
    {
        Ask("1", 10);
        _tasks.Infos["1"] = new PoolTaskInfo("Task 1", "Body", [], [], Autopilot.Core.Net.LinkTrust.Topic);

        var result = await Review().RunAsync(null, null, null, CancellationToken.None);

        Assert.Equal(1, result.Left);
        Assert.Empty(_master.Asked);
        Assert.Empty(_tasks.Answers);
        Assert.Empty(new Autopilot.Core.Net.TrustedSiteStore(_workspace, "demo").List());
    }

    [Fact]
    public async Task At_the_decision_limit_one_question_is_answered_and_the_others_are_held()
    {
        _config = new PoolConfig { Master = new PoolMasterConfig { MaxDecisions = 1 } };
        Ask("1", 30);
        Ask("2", 20);
        Ask("3", 10);

        var result = await Review().RunAsync(null, null, null, CancellationToken.None);

        Assert.Equal(1, result.Answered);
        Assert.Equal(2, result.Held);
        Assert.Single(_state.Decisions());
        Assert.Equal(["1"], _master.Asked);
        Assert.All(_state.Review().Notes(), n => Assert.Equal(MasterReviewOutcomes.Held, n.Outcome));
        Assert.Equal(["2", "3"], _state.Review().Notes().Select(n => n.WorkItemId).Order().ToArray());
        Assert.Contains(PoolDecisionLimit.WaitPrefix, _state.Review().Notes()[0].Reason, StringComparison.Ordinal);
        Assert.Empty(_pool.List());
        Assert.Empty(_state.Parked());
    }

    [Fact]
    public async Task A_used_up_agent_run_budget_runs_nothing()
    {
        _config = new PoolConfig { Budget = new PoolBudgetConfig { MaxAgentRuns = 0 } };
        Ask("1", 10);

        var result = await Review().RunAsync(null, null, null, CancellationToken.None);

        Assert.Equal(0, result.Answered);
        Assert.Empty(_master.Asked);
        Assert.Empty(_state.Decisions());
        var note = Assert.Single(_state.Review().Notes());
        Assert.Equal(MasterReviewOutcomes.NotRun, note.Outcome);
        Assert.Contains("budget", note.Reason, StringComparison.Ordinal);
        Assert.Empty(_pool.List());
    }

    [Fact]
    public async Task Undo_restores_the_question_without_adding_the_task_to_the_pool()
    {
        var local = new LocalTaskService(_workspace, "demo");
        var task = local.Add("Pick one", "Body text.");
        var id = task.Id;
        var number = int.Parse(id);
        await _triage.SaveAsync(new WorkItem(id, task.Title, task.Body, []),
            new TriageResult(TriageLabel.NeedsHuman, "Which one?", [], RiskLevel.Low, ["First", "Second"], 1), CancellationToken.None);
        Ask(id, 10);

        await Review().RunAsync(id, null, null, CancellationToken.None);
        var decision = Assert.Single(_state.Decisions());
        // The pool's task source writes the answer into the text and triage runs again.
        local.Update(number, null, task.Body + "\n\nAnswer: option 1 (pool master)\nReason: Easy to undo.", "test");
        await File.WriteAllTextAsync(_triage.JsonPath(id), "{}");

        Assert.True(SelfAnsweredAudit.Undo(_state, _pool, local, decision.Id, "me", _clock.GetUtcNow(), _triage));

        Assert.NotNull(_state.Decision(decision.Id)!.RevertedAt);
        Assert.DoesNotContain("pool master", local.Get(number)!.Body, StringComparison.Ordinal);
        var restored = await _triage.LoadRecordAsync(id, CancellationToken.None);
        Assert.Equal(TriageLabel.NeedsHuman, restored!.Result.Label);
        Assert.Equal(["First", "Second"], restored.Result.Options);
        Assert.Empty(_pool.List());
        Assert.Empty(_state.Parked());
    }

    [Fact]
    public async Task Undo_restores_a_verdict_without_a_risk_as_high_risk()
    {
        // ADR 0345: a rating that is missing counts as high, also in the copy the undo writes back.
        var local = new LocalTaskService(_workspace, "demo");
        var task = local.Add("Pick one", "Body text.");
        await _triage.SaveAsync(new WorkItem(task.Id, task.Title, task.Body, []),
            new TriageResult(TriageLabel.NeedsHuman, "Which one?", [], RiskLevel.Low, ["First", "Second"], 1), CancellationToken.None);
        var path = _triage.JsonPath(task.Id);
        var stored = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        Assert.True(stored["result"]!.AsObject().Remove("risk"));
        await File.WriteAllTextAsync(path, stored.ToJsonString());
        Ask(task.Id, 10);
        await Review().RunAsync(task.Id, null, null, CancellationToken.None);

        Assert.True(SelfAnsweredAudit.Undo(_state, _pool, local, Assert.Single(_state.Decisions()).Id, "me", _clock.GetUtcNow(), _triage));

        var restored = await _triage.LoadRecordAsync(task.Id, CancellationToken.None);
        Assert.Equal(RiskLevel.High, restored!.Result.Risk);
        Assert.False(restored.Result.RatedForHold);
    }

    [Fact]
    public async Task A_second_review_is_refused_while_one_runs_and_a_review_needs_the_master_on()
    {
        Ask("1", 10);
        Assert.True(_state.Review().TryBegin("web", Environment.ProcessId, 1, _clock.GetUtcNow()));
        await Assert.ThrowsAsync<MasterReviewRunningException>(() => Review().RunAsync(null, null, null, CancellationToken.None));

        // The process a web start launched takes over its own claim.
        var result = await Review().RunAsync(null, "web", null, CancellationToken.None);
        Assert.Equal(1, result.Answered);

        _config = new PoolConfig { Master = new PoolMasterConfig { Enabled = false } };
        await Assert.ThrowsAsync<MasterReviewRefusedException>(() => Review().RunAsync(null, null, null, CancellationToken.None));
    }

    [Fact]
    public async Task A_question_that_is_not_eligible_is_refused_with_a_reason()
    {
        Ask("1", 10);
        var inPool = _entries[0] with { InPool = true };
        _entries[0] = inPool;

        var refused = await Assert.ThrowsAsync<MasterReviewRefusedException>(() => Review().RunAsync("1", null, null, CancellationToken.None));

        Assert.Contains("in the pool", refused.Message, StringComparison.Ordinal);
        Assert.Empty(_master.Asked);
    }
}
