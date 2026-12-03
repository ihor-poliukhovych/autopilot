using Autopilot.Core.Knowledge;
using Autopilot.Core.Roles;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Knowledge;

public sealed class KbMaintenanceRunTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class FakeSource(params KbFinishedTask[] all) : IFinishedTaskSource
    {
        public Task<IReadOnlyList<KbFinishedTask>> FinishedSinceAsync(DateTimeOffset? since, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<KbFinishedTask>>(all.Where(t => since is null || t.FinishedAt > since).ToList());
    }

    private sealed class ThrowingKeeper : IKnowledgeKeeper
    {
        public Task<IReadOnlyList<KbProposal>> ProposeAsync(IReadOnlyList<FinishedTask> finishedTasks, IReadOnlyList<KbEntry> entries, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("agent failed");
    }

    private static KbFinishedTask Task1(string id, int day) => new(new FinishedTask(id, "Title " + id, "Summary " + id), T0.AddDays(day));

    private KbProposalStore NewStore() => new(new Ws(Path.Combine(_temp, "ws")), "demo");

    [Fact]
    public async Task Skips_when_nothing_was_done()
    {
        var keeper = new FakeKnowledgeKeeper();
        var store = NewStore();
        var run = new KbMaintenanceRun(new FakeSource(), keeper, store, new InMemoryKbLastRunMarker(), new CountingAgentRunBudget(5));

        var result = await run.RunAsync();

        Assert.Equal(KbMaintenanceOutcome.SkippedNothingDone, result.Outcome);
        Assert.True(result.Skipped);
        Assert.Empty(keeper.Calls);
        Assert.Empty(store.List());
    }

    [Fact]
    public async Task Proposals_are_stored_and_keeper_called_once()
    {
        var keeper = new FakeKnowledgeKeeper();
        var store = NewStore();
        var budget = new CountingAgentRunBudget(3);
        var run = new KbMaintenanceRun(new FakeSource(Task1("1", 1), Task1("2", 2)), keeper, store, new InMemoryKbLastRunMarker(), budget);

        var result = await run.RunAsync();

        Assert.Equal(KbMaintenanceOutcome.Completed, result.Outcome);
        Assert.Equal(2, result.Added);
        Assert.Equal(0, result.Dropped);
        Assert.Equal(2, Assert.Single(keeper.Calls).Tasks.Count);
        Assert.Equal(2, store.List(KbProposalStatus.Pending).Count);
        Assert.Equal(2, budget.Remaining);
    }

    [Fact]
    public async Task Rejected_duplicate_is_dropped()
    {
        var store = NewStore();
        var first = store.Add(new KbProposal(KbProposalKind.NewEntry, "docs/knowledge/task-1.md", "# Title 1\n\nSummary 1\n", ["1"]));
        Assert.True(store.Reject(first!.Id));
        var run = new KbMaintenanceRun(new FakeSource(Task1("1", 1), Task1("2", 2)), new FakeKnowledgeKeeper(), store, new InMemoryKbLastRunMarker(), new CountingAgentRunBudget(1));

        var result = await run.RunAsync();

        Assert.Equal(1, result.Added);
        Assert.Equal(1, result.Dropped);
        Assert.Single(store.List(KbProposalStatus.Pending));
    }

    [Fact]
    public async Task Pending_duplicate_is_dropped()
    {
        var store = NewStore();
        var source = new FakeSource(Task1("1", 1));
        var first = await new KbMaintenanceRun(source, new FakeKnowledgeKeeper(), store, new InMemoryKbLastRunMarker(), new CountingAgentRunBudget(1)).RunAsync();
        Assert.Equal(1, first.Added);

        var second = await new KbMaintenanceRun(source, new FakeKnowledgeKeeper(), store, new InMemoryKbLastRunMarker(), new CountingAgentRunBudget(1)).RunAsync();

        Assert.Equal(0, second.Added);
        Assert.Equal(1, second.Dropped);
        Assert.Single(store.List(KbProposalStatus.Pending));
    }

    [Fact]
    public async Task Keeper_receives_the_current_kb_entries()
    {
        var keeper = new FakeKnowledgeKeeper();
        var entry = new KbEntry { Path = "docs/knowledge/a.md", Title = "A", Kind = "rule" };
        var run = new KbMaintenanceRun(new FakeSource(Task1("1", 1)), keeper, NewStore(), new InMemoryKbLastRunMarker(), new CountingAgentRunBudget(1), () => [entry]);

        await run.RunAsync();

        Assert.Equal("docs/knowledge/a.md", Assert.Single(Assert.Single(keeper.Calls).Entries).Path);
    }

    [Fact]
    public async Task Budget_exhausted_skips_without_keeper_call_or_marker_move()
    {
        var keeper = new FakeKnowledgeKeeper();
        var marker = new InMemoryKbLastRunMarker(T0);
        var store = NewStore();
        var run = new KbMaintenanceRun(new FakeSource(Task1("1", 1)), keeper, store, marker, new CountingAgentRunBudget(0));

        var result = await run.RunAsync();

        Assert.Equal(KbMaintenanceOutcome.SkippedBudget, result.Outcome);
        Assert.Empty(keeper.Calls);
        Assert.Empty(store.List());
        Assert.Equal(T0, marker.Get());
    }

    [Fact]
    public async Task Marker_moves_after_success_so_next_run_reads_only_newer_tasks()
    {
        var keeper = new FakeKnowledgeKeeper();
        var marker = new InMemoryKbLastRunMarker();
        var source = new FakeSource(Task1("1", 1), Task1("2", 3));
        var run = new KbMaintenanceRun(source, keeper, NewStore(), marker, new CountingAgentRunBudget(5));

        await run.RunAsync();
        Assert.Equal(T0.AddDays(3), marker.Get());

        var second = await run.RunAsync();
        Assert.Equal(KbMaintenanceOutcome.SkippedNothingDone, second.Outcome);
        Assert.Single(keeper.Calls);
    }

    [Fact]
    public async Task Marker_stays_when_keeper_throws()
    {
        var marker = new InMemoryKbLastRunMarker(T0);
        var store = NewStore();
        var run = new KbMaintenanceRun(new FakeSource(Task1("1", 1)), new ThrowingKeeper(), store, marker, new CountingAgentRunBudget(5));

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.RunAsync());

        Assert.Equal(T0, marker.Get());
        Assert.Empty(store.List());
    }

    [Fact]
    public async Task A_proposal_that_cannot_apply_is_stored_as_needs_a_rewrite()
    {
        var store = NewStore();
        var bad = new KbProposal(KbProposalKind.ChangeEntry, "docs/knowledge/a.md", "@@ ## S\n-old\n+new\n", ["1"]);
        var ok = new KbProposal(KbProposalKind.NewEntry, "docs/knowledge/b.md", "# B\n", ["1"]);
        var run = new KbMaintenanceRun(new FakeSource(Task1("1", 1)), new FakeKnowledgeKeeper([bad, ok]), store, new InMemoryKbLastRunMarker(), new CountingAgentRunBudget(1),
            cannotApply: p => p.Kind == KbProposalKind.ChangeEntry ? "hunk 1 does not match the file" : null);

        await run.RunAsync();

        var stored = store.List();
        Assert.Equal(2, stored.Count);
        Assert.Equal("hunk 1 does not match the file", stored.Single(p => p.Kind == KbProposalKind.ChangeEntry).RewriteReason);
        Assert.False(stored.Single(p => p.Kind == KbProposalKind.NewEntry).NeedsRewrite);
    }
}
