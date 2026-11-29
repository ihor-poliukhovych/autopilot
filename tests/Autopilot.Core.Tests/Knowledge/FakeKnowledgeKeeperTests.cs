using Autopilot.Core.Knowledge;
using Autopilot.Core.Roles;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Knowledge;

public sealed class FakeKnowledgeKeeperTests : IDisposable
{
    private static readonly FinishedTask[] Tasks = [new("12", "Add cache", "Added a cache."), new("13", "Fix bug", "Fixed it.")];
    private static readonly KbEntry[] Entries = [new() { Path = "docs/knowledge/a.md", Title = "A", Kind = "note" }];

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    [Fact]
    public async Task Configured_proposals_are_returned_and_inputs_recorded()
    {
        var configured = new[] { new KbProposal(KbProposalKind.NewEntry, "docs/knowledge/x.md", "text", ["12"]) };
        var fake = new FakeKnowledgeKeeper(configured);

        var result = await fake.ProposeAsync(Tasks, Entries);

        Assert.Equal(configured, result);
        var call = Assert.Single(fake.Calls);
        Assert.Equal(Tasks, call.Tasks);
        Assert.Equal(Entries, call.Entries);
    }

    [Fact]
    public async Task Default_is_deterministic_one_proposal_per_task()
    {
        var fake = new FakeKnowledgeKeeper();
        var first = await fake.ProposeAsync(Tasks, Entries);
        var second = await fake.ProposeAsync(Tasks, Entries);

        Assert.Equal(2, first.Count);
        Assert.Equal(first.Select(p => p.Fingerprint), second.Select(p => p.Fingerprint));
    }

    [Fact]
    public async Task Empty_task_list_gives_empty_result()
    {
        var configured = new FakeKnowledgeKeeper([new KbProposal(KbProposalKind.NewEntry, "docs/knowledge/x.md", "text", ["1"])]);
        Assert.Empty(await configured.ProposeAsync([], Entries));
        Assert.Empty(await new FakeKnowledgeKeeper().ProposeAsync([], []));
    }

    [Fact]
    public async Task Returned_proposals_can_be_added_to_the_store()
    {
        var store = new KbProposalStore(new Ws(Path.Combine(_temp, "ws")), "demo");
        var result = await new FakeKnowledgeKeeper().ProposeAsync(Tasks, Entries);

        foreach (var proposal in result)
        {
            Assert.NotNull(store.Add(proposal));
        }

        Assert.Equal(2, store.List(KbProposalStatus.Pending).Count);
    }
}
