using System.Text.Json.Nodes;
using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Tools;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Knowledge;

/// <summary>ADR 0118: the workspace store is read next to the repository's entries, and its entry wins at the same path.</summary>
public sealed class KbWorkspaceStoreTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    private string Repo => Path.Combine(_temp, "repo");

    private string Store => Path.Combine(_temp, "data", "kb");

    public KbWorkspaceStoreTests()
    {
        Write(Repo, "docs/knowledge/naming.md", "Naming", "Use PascalCase.");
        Write(Repo, "docs/knowledge/both.md", "Both", "From the repository.");
        Write(Store, "docs/knowledge/both.md", "Both", "From the workspace.");
        Write(Store, "docs/knowledge/style.md", "Style", "Four spaces.");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp)) Directory.Delete(_temp, recursive: true);
    }

    private static void Write(string root, string path, string title, string body)
    {
        var full = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, $"---\ntitle: {title}\nkind: rule\n---\n{body}\n");
    }

    [Fact]
    public void Scan_with_the_store_merges_entries_and_the_store_wins_at_the_same_path()
    {
        var tree = KnowledgeScanner.ScanWithWorkspace(Repo, Store);

        Assert.Equal(["docs/knowledge/both.md", "docs/knowledge/naming.md", "docs/knowledge/style.md"], tree.Entries.Select(e => e.Path).Order(StringComparer.Ordinal));
        Assert.Contains("From the workspace.", tree.Find("docs/knowledge/both.md")!.Body);
        Assert.Equal(3, tree.Root.Children.Count);
        Assert.DoesNotContain(KnowledgeScanner.ScanWithWorkspace(Repo, null).Entries, e => e.Path.EndsWith("style.md", StringComparison.Ordinal));
    }

    [Fact]
    public void Config_defaults_to_the_repository_and_rejects_an_unknown_value()
    {
        Assert.Equal(KbStorage.Repository, ConfigLoader.Parse("{}").Kb.Storage);
        Assert.Equal(KbStorage.Workspace, ConfigLoader.Parse("""{ "kb": { "storage": "workspace" } }""").Kb.Storage);
        Assert.Contains(ConfigLoader.Validate(new AutopilotConfig { Kb = new KbConfig { Storage = "cloud" } }), p => p.Contains("kb.storage", StringComparison.Ordinal));
        Assert.Empty(ConfigLoader.Validate(new AutopilotConfig { Kb = new KbConfig { Storage = KbStorage.Workspace } }));
    }

    [Fact]
    public async Task The_tools_list_search_and_read_the_store_next_to_the_repository()
    {
        var registry = new ToolRegistry();
        registry.AddConnector(KbToolConnector.ForProject(Repo, new AutopilotConfig { Kb = new KbConfig { Storage = KbStorage.Workspace } },
            Path.Combine(_temp, "idx", "kb.db"), new KbProposalStore(new Ws(Path.Combine(_temp, "ws")), "demo"), "1", Path.Combine(_temp, "data")));

        async Task<JsonNode> Call(string tool, string json) => (await registry.InvokeAsync(tool, JsonNode.Parse(json))).Output!;

        var list = (await Call("kb_list", "{}"))["entries"]!.AsArray().Select(e => e!["path"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["docs/knowledge/both.md", "docs/knowledge/naming.md", "docs/knowledge/style.md"], list);
        Assert.Contains("From the workspace.", (await Call("kb_read", """{"path":"docs/knowledge/both.md"}"""))["content"]!.GetValue<string>());
        Assert.Contains("PascalCase", (await Call("kb_read", """{"path":"docs/knowledge/naming.md"}"""))["content"]!.GetValue<string>());
        var hits = (await Call("kb_search", """{"query":"spaces"}"""))["hits"]!.AsArray();
        Assert.Equal("docs/knowledge/style.md", hits[0]!["path"]!.GetValue<string>());
    }

    [Fact]
    public async Task Without_the_workspace_setting_the_store_is_still_read_when_it_holds_entries_ADR_0119()
    {
        var registry = new ToolRegistry();
        registry.AddConnector(KbToolConnector.ForProject(Repo, new AutopilotConfig(), Path.Combine(_temp, "idx", "kb.db"),
            new KbProposalStore(new Ws(Path.Combine(_temp, "ws")), "demo"), "1", Path.Combine(_temp, "data")));

        var list = (await registry.InvokeAsync("kb_list", JsonNode.Parse("{}"))).Output!["entries"]!.AsArray();

        Assert.Equal(3, list.Count);
    }
}
