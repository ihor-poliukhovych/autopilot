using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Roles;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Knowledge;

public sealed class ClaudeKnowledgeKeeperTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public ClaudeKnowledgeKeeperTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class FakeAgent(string json, bool succeeded = true) : IAgentRunner
    {
        public List<AgentRunRequest> Requests { get; } = [];

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            using var doc = JsonDocument.Parse(json);
            return Task.FromResult(new AgentRunResult(succeeded, "", succeeded ? doc.RootElement.Clone() : null, 1, TokenUsage.Zero, TimeSpan.Zero, null, succeeded ? null : "boom"));
        }
    }

    private sealed class FakeSource(params KbFinishedTask[] all) : IFinishedTaskSource
    {
        public Task<IReadOnlyList<KbFinishedTask>> FinishedSinceAsync(DateTimeOffset? since, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<KbFinishedTask>>(all.Where(t => since is null || t.FinishedAt > since).ToList());
    }

    private static KbFinishedTask Merged(string id, int day) =>
        new(new FinishedTask(id, "Title " + id, "")
        {
            Text = "Text of " + id,
            DiffSummary = "1 file changed in " + id,
            ChangedPaths = [$"src/Thing{id}.cs"],
        }, T0.AddDays(day));

    private const string ThreeKinds = """
        {"proposals":[
          {"kind":"new-entry","path":"docs/knowledge/a.md","content":"# A\n\ntext","reason":"new","sources":["7"]},
          {"kind":"change-entry","path":"docs/knowledge/b.md","content":"@@ -1 +1 @@\n-old\n+new","sources":["8"]},
          {"kind":"mark-stale","path":"docs/knowledge/c.md","content":"default moved","sources":["7","8"]}
        ]}
        """;

    [Fact]
    public async Task Merged_tasks_give_proposals_with_their_source_ids_and_no_file_is_written()
    {
        var kbFolder = Path.Combine(_temp, "repo", "docs", "knowledge");
        Directory.CreateDirectory(kbFolder);
        File.WriteAllText(Path.Combine(kbFolder, "b.md"), "old");
        var before = Directory.GetFiles(Path.Combine(_temp, "repo"), "*", SearchOption.AllDirectories).Order().ToList();

        var agent = new FakeAgent(ThreeKinds);
        var keeper = new ClaudeKnowledgeKeeper(agent, Path.Combine(_temp, "repo"), Path.Combine(_temp, "runs"));
        var store = new KbProposalStore(new Ws(Path.Combine(_temp, "ws")), "demo");
        var run = new KbMaintenanceRun(new FakeSource(Merged("7", 1), Merged("8", 2)), keeper, store, new InMemoryKbLastRunMarker(), new CountingAgentRunBudget(1));

        var result = await run.RunAsync();

        Assert.Equal(KbMaintenanceOutcome.Completed, result.Outcome);
        Assert.Equal(3, result.Added);
        var stored = store.List(KbProposalStatus.Pending);
        Assert.Equal([KbProposalKind.NewEntry, KbProposalKind.ChangeEntry, KbProposalKind.MarkStale], stored.Select(p => p.Kind));
        Assert.All(stored, p => Assert.NotEmpty(p.SourceTaskIds));
        Assert.Equal(["7", "8"], stored[2].SourceTaskIds);
        Assert.Equal("old", File.ReadAllText(Path.Combine(kbFolder, "b.md")));
        Assert.Equal(before, Directory.GetFiles(Path.Combine(_temp, "repo"), "*", SearchOption.AllDirectories).Order().ToList());
    }

    [Fact]
    public async Task A_proposal_from_the_keeper_stores_the_prompt_version_and_a_person_s_has_none()
    {
        var agent = new FakeAgent(ThreeKinds);
        var keeper = new ClaudeKnowledgeKeeper(agent, _temp, Path.Combine(_temp, "runs"));
        var store = new KbProposalStore(new Ws(Path.Combine(_temp, "ws")), "demo");
        var run = new KbMaintenanceRun(new FakeSource(Merged("7", 1), Merged("8", 2)), keeper, store, new InMemoryKbLastRunMarker(), new CountingAgentRunBudget(1));
        await run.RunAsync();

        var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(ClaudeKnowledgeKeeper.SystemPrompt + ClaudeKnowledgeKeeper.Schema))).ToLowerInvariant()[..12];
        Assert.Equal(expected, ClaudeKnowledgeKeeper.PromptVersion);
        Assert.Matches("^[0-9a-f]{12}$", ClaudeKnowledgeKeeper.PromptVersion);
        var stored = store.List();
        Assert.Equal(3, stored.Count);
        Assert.All(stored, p => Assert.Equal(expected, p.KeeperPromptVersion));
        Assert.Equal(expected, store.Get(stored[0].Id)!.KeeperPromptVersion);

        var person = store.Add(new KbProposal(KbProposalKind.NewEntry, "docs/knowledge/p.md", "# P", ["1"]))!;
        Assert.Equal("", person.KeeperPromptVersion);
        Assert.Equal("", store.Get(person.Id)!.KeeperPromptVersion);
    }

    [Fact]
    public void Changing_one_character_of_the_system_prompt_changes_the_version()
    {
        var changed = ClaudeKnowledgeKeeper.SystemPrompt[..^1] + "!";
        Assert.NotEqual(ClaudeKnowledgeKeeper.PromptVersion, ClaudeKnowledgeKeeper.ComputeVersion(changed, ClaudeKnowledgeKeeper.Schema));
        Assert.Equal(ClaudeKnowledgeKeeper.PromptVersion, ClaudeKnowledgeKeeper.ComputeVersion(ClaudeKnowledgeKeeper.SystemPrompt, ClaudeKnowledgeKeeper.Schema));
    }

    [Fact]
    public void A_database_without_the_version_column_still_opens_with_empty_versions()
    {
        var ws = new Ws(Path.Combine(_temp, "ws-old"));
        var store = new KbProposalStore(ws, "demo");
        store.Add(new KbProposal(KbProposalKind.NewEntry, "docs/knowledge/o.md", "# O", ["1"]));
        using (var connection = ws.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "ALTER TABLE kb_proposals DROP COLUMN base_commit; ALTER TABLE kb_proposals DROP COLUMN revision; ALTER TABLE kb_proposals DROP COLUMN edited; ALTER TABLE kb_proposals DROP COLUMN keeper_prompt_version; ALTER TABLE pool_parked DROP COLUMN code; ALTER TABLE pool_decisions DROP COLUMN chosen_option; ALTER TABLE pool_decisions DROP COLUMN options_json; ALTER TABLE pool_decisions DROP COLUMN carried_from; ALTER TABLE pool_status DROP COLUMN step; ALTER TABLE task_locks DROP COLUMN token; ALTER TABLE task_locks DROP COLUMN expires_at; ALTER TABLE project_locks DROP COLUMN token; ALTER TABLE project_locks DROP COLUMN expires_at; DELETE FROM schema_version WHERE version >= 24;";
            command.ExecuteNonQuery();
        }

        var again = new KbProposalStore(new Ws(Path.Combine(_temp, "ws-old")), "demo");
        Assert.Equal("", Assert.Single(again.List()).KeeperPromptVersion);
    }

    [Fact]
    public async Task The_agent_is_read_only_and_gets_the_tasks_and_the_current_entries()
    {
        var agent = new FakeAgent("""{"proposals":[]}""");
        var keeper = new ClaudeKnowledgeKeeper(agent, _temp, Path.Combine(_temp, "runs"));
        var entry = new KbEntry { Path = "docs/knowledge/x.md", Title = "Entry X", Kind = "feature", Body = "Body of X" };

        var result = await keeper.ProposeAsync([Merged("7", 1).Task], [entry]);

        Assert.Empty(result);
        var request = Assert.Single(agent.Requests);
        Assert.Equal(["Read", "Grep", "Glob"], request.RoleConfig.AllowedTools);
        Assert.Empty(request.WritablePaths);
        foreach (var expected in new[] { "Task 7: Title 7", "Text of 7", "1 file changed in 7", "src/Thing7.cs", "docs/knowledge/x.md", "Body of X" })
        {
            Assert.Contains(expected, request.Prompt);
        }
    }

    [Fact]
    public void Parse_drops_proposals_without_a_known_source_or_with_a_bad_path()
    {
        using var doc = JsonDocument.Parse("""
            {"proposals":[
              {"kind":"new-entry","path":"docs/knowledge/ok.md","content":"x","sources":["7","99"]},
              {"kind":"new-entry","path":"docs/knowledge/nosource.md","content":"x","sources":["99"]},
              {"kind":"new-entry","path":"../outside.md","content":"x","sources":["7"]},
              {"kind":"delete-entry","path":"docs/knowledge/d.md","content":"x","sources":["7"]},
              {"kind":"new-entry","path":"docs/knowledge/empty.md","content":"","sources":["7"]}
            ]}
            """);

        var result = ClaudeKnowledgeKeeper.Parse(doc.RootElement, ["7"]);

        var only = Assert.Single(result);
        Assert.Equal("docs/knowledge/ok.md", only.TargetPath);
        Assert.Equal(["7"], only.SourceTaskIds);
    }

    private const string AdrText =
        "# 0013. Default pool concurrency is four\n\n## Status\n\nproposed\n\n## Date\n\n2026-11-30\n\n## Context\n\nTwo was too slow.\n\n" +
        "## Decision\n\nThe default of pool.concurrency is 4.\n\n## Consequences\n\nGood: faster.\n\nBad: more load.\n\n" +
        "## Alternatives considered\n\nKeep 2: too slow.\n";

    private static string AdrAnswer(string content) =>
        JsonSerializer.Serialize(new
        {
            proposals = new[] { new { kind = "new-entry", path = "docs/adr/0013-default-pool-concurrency.md", content, reason = "default changed", sources = new[] { "7" } } },
        });

    [Fact]
    public async Task A_task_that_changed_a_default_gives_an_adr_proposal_that_is_written_only_on_accept()
    {
        var repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(repo, "docs", "adr"));
        var agent = new FakeAgent(AdrAnswer(AdrText));
        var keeper = new ClaudeKnowledgeKeeper(agent, repo, Path.Combine(_temp, "runs"));
        var store = new KbProposalStore(new Ws(Path.Combine(_temp, "ws")), "demo");
        var task = new KbFinishedTask(new FinishedTask("7", "Raise the default concurrency", "") { Text = "pool.concurrency default goes from 2 to 4", ChangedPaths = ["src/PoolSettings.cs"] }, T0.AddDays(1));
        var run = new KbMaintenanceRun(new FakeSource(task), keeper, store, new InMemoryKbLastRunMarker(), new CountingAgentRunBudget(1));

        await run.RunAsync();

        Assert.Contains("docs/adr/template.md", agent.Requests[0].SystemPrompt);
        var proposal = Assert.Single(store.List(KbProposalStatus.Pending));
        Assert.Equal(KbProposalKind.NewEntry, proposal.Kind);
        Assert.Equal("docs/adr/0013-default-pool-concurrency.md", proposal.TargetPath);
        Assert.Equal(["7"], proposal.SourceTaskIds);
        var file = Path.Combine(repo, "docs", "adr", "0013-default-pool-concurrency.md");
        Assert.False(File.Exists(file));

        KbProposalApplier.Accept(store, repo, proposal.Id, new DateOnly(2026, 11, 30));

        var written = File.ReadAllText(file);
        Assert.StartsWith("# 0013. Default pool concurrency is four", written);
        Assert.Contains("## Alternatives considered", written);
        Assert.DoesNotContain("---", written);
    }

    [Fact]
    public void An_adr_that_does_not_follow_the_template_or_changes_an_adr_is_dropped()
    {
        using var noSections = JsonDocument.Parse(AdrAnswer("# 0013. Title\n\njust text"));
        using var change = JsonDocument.Parse("""{"proposals":[{"kind":"change-entry","path":"docs/adr/0001-x.md","content":"@@ -1 +1 @@\n-a\n+b","sources":["7"]}]}""");

        Assert.Empty(ClaudeKnowledgeKeeper.Parse(noSections.RootElement, ["7"]));
        Assert.Empty(ClaudeKnowledgeKeeper.Parse(change.RootElement, ["7"]));
    }

    [Fact]
    public async Task A_failed_agent_run_throws_and_stores_nothing()
    {
        var keeper = new ClaudeKnowledgeKeeper(new FakeAgent("{}", succeeded: false), _temp, Path.Combine(_temp, "runs"));
        var store = new KbProposalStore(new Ws(Path.Combine(_temp, "ws")), "demo");
        var marker = new InMemoryKbLastRunMarker();
        var run = new KbMaintenanceRun(new FakeSource(Merged("7", 1)), keeper, store, marker, new CountingAgentRunBudget(1));

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.RunAsync());

        Assert.Empty(store.List());
        Assert.Null(marker.Get());
    }
}
