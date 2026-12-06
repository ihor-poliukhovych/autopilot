using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

public sealed class SelfAnsweredAuditTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolStateStore _state;
    private readonly PoolService _pool;
    private readonly LocalTaskService _tasks;
    private readonly DateTimeOffset _at = new(2026, 11, 28, 1, 0, 0, TimeSpan.Zero);

    public SelfAnsweredAuditTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _state = new PoolStateStore(_workspace, "demo");
        _pool = new PoolService(_workspace, "demo");
        _tasks = new LocalTaskService(_workspace, "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private PoolDecision SelfAnswered(string id, string category = PoolCategories.StoredData) =>
        _state.AddDecision(id, DecisionKinds.Answer, "Which one?", "option 1", "Easy to undo.", category, _at, selfAnsweredForHuman: true);

    private static ImplementResult Done(string id) => new(id, ImplementOutcome.Published, "ok", "autopilot/" + id);

    [Fact]
    public void The_list_shows_only_self_answered_decisions_with_category_reason_time_and_task()
    {
        _state.AddDecision("1", DecisionKinds.Answer, "q", "a", "r", PoolCategories.Other, _at);
        var mine = SelfAnswered("2");

        var item = Assert.Single(SelfAnsweredAudit.List(_state));

        Assert.Equal(mine.Id, item.Id);
        Assert.Equal("2", item.WorkItemId);
        Assert.Equal(PoolCategories.StoredData, item.Category);
        Assert.Equal("Easy to undo.", item.Reason);
        Assert.Equal(_at, item.CreatedAt);
    }

    [Fact]
    public void The_list_leaves_out_an_undone_decision()
    {
        var d = SelfAnswered("2");
        Assert.True(SelfAnsweredAudit.Undo(_state, _pool, _tasks, d.Id, "person", _at));

        Assert.Empty(SelfAnsweredAudit.List(_state));
    }

    [Fact]
    public void Undo_removes_the_answer_reopens_the_question_and_parks_the_task_again()
    {
        var task = _tasks.Add("Task", "Make it faster.\n\nAnswer: option 1 (pool master) By name.\nReason: Easy to undo.");
        var id = task.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var d = SelfAnswered(id);

        Assert.True(SelfAnsweredAudit.Undo(_state, _pool, _tasks, d.Id, "person", _at.AddHours(1)));

        Assert.DoesNotContain("(pool master)", _tasks.Get(task.Number)!.Body, StringComparison.Ordinal);
        Assert.Equal(_at.AddHours(1), _state.Decision(d.Id)!.RevertedAt);
        var parked = Assert.Single(_state.Parked());
        Assert.Equal(id, parked.WorkItemId);
        Assert.Equal(PoolCategories.StoredData, parked.Category);
    }

    [Fact]
    public void Undo_of_an_unknown_or_already_undone_decision_returns_false_and_changes_nothing()
    {
        Assert.False(SelfAnsweredAudit.Undo(_state, _pool, _tasks, 999, "person", _at));

        var d = SelfAnswered("7");
        Assert.True(SelfAnsweredAudit.Undo(_state, _pool, _tasks, d.Id, "person", _at));
        _state.Unpark("7");
        Assert.False(SelfAnsweredAudit.Undo(_state, _pool, _tasks, d.Id, "person", _at.AddHours(2)));

        Assert.Equal(_at, _state.Decision(d.Id)!.RevertedAt);
        Assert.Empty(_state.Parked());
    }

    [Fact]
    public void Undo_of_an_ordinary_decision_does_not_park_the_task()
    {
        var d = _state.AddDecision("3", DecisionKinds.Answer, "q", "a", "r", PoolCategories.Other, _at);

        Assert.True(SelfAnsweredAudit.Undo(_state, _pool, _tasks, d.Id, "person", _at));

        Assert.Empty(_state.Parked());
    }

    [Fact]
    public void The_report_has_a_separate_section_and_does_not_repeat_self_answered_decisions_in_the_master_section()
    {
        var result = new PoolRunResult([Done("1")], [], [], [], null, null)
        {
            Decisions =
            [
                new PoolDecision(1, "1", DecisionKinds.Answer, "q", "option 1", "Easy to undo.", PoolCategories.StoredData, _at, null, true),
                new PoolDecision(2, "2", DecisionKinds.Answer, "q", "option 2", "Plain.", PoolCategories.Other, _at, null),
            ],
        };

        var report = PoolRunner.Report(result, _at);

        var parts = report.Split("## Answered in Autopilot mode", StringSplitOptions.None);
        Assert.Equal(2, parts.Length);
        var (master, autopilot) = (parts[0], parts[1]);
        Assert.Contains("1 [stored-data]: option 1. Why: Easy to undo.", autopilot, StringComparison.Ordinal);
        Assert.DoesNotContain("2 [", autopilot.Split("## Bugs", StringSplitOptions.None)[0], StringComparison.Ordinal);
        Assert.Contains("2 (answer): option 2. Why: Plain.", master, StringComparison.Ordinal);
        Assert.DoesNotContain("option 1", master, StringComparison.Ordinal);
    }

    [Fact]
    public void The_report_counts_zero_merges_without_a_verdict_when_every_done_task_was_approved()
    {
        var approved = new Autopilot.Core.Gate.GateDecision(Autopilot.Core.Gate.GateOutcome.Passed, []);
        var result = new PoolRunResult([Done("1") with { Decision = approved }], [], [], [], null, null);

        var report = PoolRunner.Report(result, _at);

        Assert.Contains("Merges without review: 0 (target 0)", report, StringComparison.Ordinal);
    }

    [Fact]
    public void The_report_counts_done_tasks_with_no_decision_or_a_rejecting_decision()
    {
        var rejected = new Autopilot.Core.Gate.GateDecision(
            Autopilot.Core.Gate.GateOutcome.Rejected, [new Autopilot.Core.Gate.GateFinding("evidence.review", "No review.")]);
        var approved = new Autopilot.Core.Gate.GateDecision(Autopilot.Core.Gate.GateOutcome.Passed, []);
        var result = new PoolRunResult(
            [Done("1"), Done("2") with { Decision = rejected }, Done("3") with { Decision = approved }], [], [], [], null, null);

        var report = PoolRunner.Report(result, _at);

        Assert.Contains("Merges without review: 2 (target 0)", report, StringComparison.Ordinal);
        Assert.Single(report.Split('\n'), l => l.StartsWith("Merges without review:", StringComparison.Ordinal));
    }

    [Fact]
    public void The_report_section_reads_empty_when_nothing_was_self_answered()
    {
        var result = new PoolRunResult([], [], [], [], null, null)
        {
            Decisions = [new PoolDecision(2, "2", DecisionKinds.Answer, "q", "option 2", "Plain.", PoolCategories.Other, _at, null)],
        };

        var report = PoolRunner.Report(result, _at);

        Assert.Contains("## Answered in Autopilot mode (0)\n\nNone.", report.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }
}
