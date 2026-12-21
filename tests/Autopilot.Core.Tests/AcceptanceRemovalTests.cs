using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0257: a recorded answer only proposes to remove acceptance tests; a confirmation removes them, and until then nothing loops.</summary>
public sealed class AcceptanceRemovalTests : IDisposable
{
    private const string Body = "Build the list page.\n\n## Acceptance tests\n\n- shows the books\n- sorts by title\n- exports to CSV";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly LocalTaskService _tasks;
    private readonly TriageStore _store;

    public AcceptanceRemovalTests()
    {
        var workspace = new Ws(Path.Combine(_temp, "ws"));
        var repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        new ProjectRegistry(workspace).Add(new NewProject("shop", repo));
        _tasks = new LocalTaskService(workspace, "shop");
        _store = new TriageStore(repo, Path.Combine(_temp, "data"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class OneItem(WorkItem item) : IWorkItemSource
    {
        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WorkItem>>([item]);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult<WorkItem?>(item);

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;
    }

    private async Task<WorkItem> ProposeAsync(params int[] numbers)
    {
        var task = _tasks.Add("List page", Body);
        var item = new WorkItem(task.Id, task.Title, task.Body, []);
        await _store.SaveAsync(item, new TriageResult(TriageLabel.AgentReady, "ok", ["c"], RiskLevel.Low) { RemoveAcceptanceTests = numbers }, default);
        return item;
    }

    [Fact]
    public async Task A_proposal_leaves_every_test_in_the_list_until_it_is_confirmed()
    {
        var item = await ProposeAsync(2);

        Assert.Equal([2], await AcceptanceRemoval.PendingOfAsync(_store, item, default));
        Assert.Equal(3, _tasks.Get(1)!.AcceptanceTests.Count);
    }

    [Fact]
    public async Task Confirming_removes_exactly_the_proposed_tests_and_the_text_and_history_name_them()
    {
        await ProposeAsync(2);

        var removed = await AcceptanceRemoval.ConfirmProposedAsync(_tasks, _store, 1, "pat", default);

        Assert.Equal([(2, "sorts by title")], removed);
        var detail = _tasks.Show(1)!;
        Assert.Equal(["shows the books", "exports to CSV"], detail.Task.AcceptanceTests);
        Assert.Contains("Acceptance test 2 removed (confirmed by pat): sorts by title", detail.Task.Body, StringComparison.Ordinal);
        Assert.Contains(detail.History, h => h.Summary.Contains("acceptance test 2 removed", StringComparison.Ordinal));
        // The text changed, so the proposal is gone and cannot be confirmed twice.
        await Assert.ThrowsAsync<InvalidOperationException>(() => AcceptanceRemoval.ConfirmProposedAsync(_tasks, _store, 1, "pat", default));
    }

    [Fact]
    public void An_unconfirmed_proposed_test_does_not_hold_back_the_change_but_another_gap_still_does()
    {
        var triage = new TriageResult(TriageLabel.AgentReady, "ok", ["c"], RiskLevel.Low) { RemoveAcceptanceTests = [2] };
        AtResult[] results = [new("shows the books", AtStatus.Passed, "T1"), new("sorts by title", AtStatus.NotCovered), new("exports to CSV", AtStatus.NotCovered)];

        var rest = AcceptanceRemoval.WithoutProposed(results, triage);

        Assert.Equal(["shows the books", "exports to CSV"], rest.Select(r => r.AcceptanceTest));
        Assert.Equal(["exports to CSV"], Local.LocalPublisher.BlockingResults(new Evidence("1", triage, null, null, results)).Select(r => r.AcceptanceTest));
        Assert.Single(GateFix.GapsOf(rest));
    }

    [Fact]
    public async Task A_publish_with_only_a_proposed_test_uncovered_succeeds()
    {
        var triage = new TriageResult(TriageLabel.AgentReady, "ok", ["c"], RiskLevel.Low) { RemoveAcceptanceTests = [2] };
        var evidence = new Evidence("1", triage, new SelfReview("Done.", ["T1"], []), new ReviewResult(ReviewVerdict.Approve, []),
            [new AtResult("shows the books", AtStatus.Passed, "T1"), new AtResult("sorts by title", AtStatus.NotCovered)]);
        var request = new PublishRequest(new WorkItem("1", "task", "body", []), "autopilot/1", "diff", new GateDecision(GateOutcome.Passed, []), evidence);

        var result = await new LocalPublisher(Path.Combine(_temp, "repo")).PublishAsync(request, default);

        Assert.True(result.Succeeded, result.Error);
    }

    [Fact]
    public async Task The_master_writes_no_note_that_asks_for_a_proposed_test_and_writes_the_other_notes()
    {
        var item = await ProposeAsync(2);
        var source = new OneItem(item);

        Assert.True(await AcceptanceRemoval.NoteAsksForProposedAsync(source, _store, item.Id, "Notes for the next attempt (pool master): cover 'Sorts by title'.", default));
        Assert.False(await AcceptanceRemoval.NoteAsksForProposedAsync(source, _store, item.Id, "Notes for the next attempt (pool master): cover exports to CSV.", default));
        // An edited text makes the proposal stale: it no longer silences anything.
        var edited = item with { Body = item.Body + "\n\nMore." };
        Assert.False(await AcceptanceRemoval.NoteAsksForProposedAsync(new OneItem(edited), _store, item.Id, "cover sorts by title", default));
    }
}
