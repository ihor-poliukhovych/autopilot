using System.Text.Json.Nodes;
using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Prompts;
using Autopilot.Core.Tools;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

public sealed class KbToolConnectorTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly ToolRegistry _registry = new();
    private readonly KbProposalStore _store;

    public KbToolConnectorTests()
    {
        var kb = Path.Combine(_temp, "project", "docs", "knowledge");
        Directory.CreateDirectory(kb);
        File.WriteAllText(Path.Combine(kb, "naming.md"),
            "---\ntitle: Naming\nkind: convention\ntags: [style]\n---\n# Naming\nUse PascalCase for types.\n## Tests\nName tests with underscores.\n## Other\nMisc text.\n");
        File.WriteAllText(Path.Combine(kb, "big.md"), "---\ntitle: Big\nkind: note\n---\n# Big\n" + new string('x', 30_000));
        File.WriteAllText(Path.Combine(_temp, "project", "secret.txt"), "outside");
        _store = new KbProposalStore(new Ws(Path.Combine(_temp, "ws")), "demo");
        _registry.AddConnector(new KbToolConnector(Path.Combine(_temp, "project"), null, Path.Combine(_temp, "idx", "kb.db"), _store, "300"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp)) Directory.Delete(_temp, recursive: true);
    }

    private async Task<JsonNode> Call(string tool, string json)
    {
        var result = await _registry.InvokeAsync(tool, JsonNode.Parse(json));
        Assert.True(result.Succeeded, result.Message);
        return result.Output!;
    }

    private string[] Snapshot() =>
        Directory.GetFiles(Path.Combine(_temp, "project"), "*", SearchOption.AllDirectories)
            .OrderBy(f => f, StringComparer.Ordinal).Select(f => f + "|" + Convert.ToHexString(File.ReadAllBytes(f))).ToArray();

    [Fact]
    public void Tiers_are_read_for_search_read_list_and_write_for_propose()
    {
        var tiers = _registry.List().ToDictionary(t => t.Name, t => t.Tier);
        Assert.Equal(ToolTier.Read, tiers["kb_search"]);
        Assert.Equal(ToolTier.Read, tiers["kb_read"]);
        Assert.Equal(ToolTier.Read, tiers["kb_list"]);
        Assert.Equal(ToolTier.Write, tiers["kb_propose"]);
        Assert.Equal(["kb_list", "kb_read", "kb_search"], _registry.ListEnabled().Select(t => t.Name));
    }

    [Fact]
    public async Task Propose_is_disabled_until_enabled()
    {
        var result = await _registry.InvokeAsync("kb_propose", JsonNode.Parse("""{"kind":"NewEntry","targetPath":"a.md","content":"x"}"""));
        Assert.Equal(ToolCallStatus.Disabled, result.Status);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task Search_returns_hits_with_kind_tag_and_limit()
    {
        var all = await Call("kb_search", """{"query":"PascalCase"}""");
        Assert.Equal("docs/knowledge/naming.md", all["hits"]![0]!["path"]!.GetValue<string>());
        Assert.Single((await Call("kb_search", """{"query":"tests underscores","kind":"convention","tag":"style"}"""))["hits"]!.AsArray());
        Assert.Empty((await Call("kb_search", """{"query":"PascalCase","kind":"note"}"""))["hits"]!.AsArray());
        Assert.Single((await Call("kb_search", """{"query":"Naming OR PascalCase OR underscores OR Misc","limit":1}"""))["hits"]!.AsArray());
    }

    [Fact]
    public async Task Search_clamps_limit_and_ignores_non_integer_limit()
    {
        var kb = Path.Combine(_temp, "project", "docs", "knowledge");
        for (var i = 0; i < 60; i++)
            File.WriteAllText(Path.Combine(kb, $"bulk{i}.md"), $"---\ntitle: Bulk {i}\nkind: note\n---\n# Bulk {i}\nzebrafish\n");
        Assert.Equal(KbToolConnector.MaxSearchLimit, (await Call("kb_search", """{"query":"zebrafish","limit":1000000}"""))["hits"]!.AsArray().Count);
        Assert.Single((await Call("kb_search", """{"query":"zebrafish","limit":0}"""))["hits"]!.AsArray());
        Assert.Single((await Call("kb_search", """{"query":"zebrafish","limit":-5}"""))["hits"]!.AsArray());
        Assert.Equal(10, (await Call("kb_search", """{"query":"zebrafish","limit":1.5}"""))["hits"]!.AsArray().Count);
        Assert.Equal(10, (await Call("kb_search", """{"query":"zebrafish","limit":1e12}"""))["hits"]!.AsArray().Count);
    }

    [Fact]
    public async Task Propose_rejects_numeric_undefined_kind()
    {
        _registry.Enable("kb_propose");
        var result = await _registry.InvokeAsync("kb_propose", JsonNode.Parse("""{"kind":"7","targetPath":"a.md","content":"x"}"""));
        Assert.True(result.Succeeded, result.Message);
        Assert.NotNull(result.Output!["error"]);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task List_returns_entries()
    {
        var entries = (await Call("kb_list", "{}"))["entries"]!.AsArray();
        Assert.Equal(["docs/knowledge/big.md", "docs/knowledge/naming.md"], entries.Select(e => e!["path"]!.GetValue<string>()).Order());
    }

    [Fact]
    public async Task Read_returns_content_and_a_section_by_heading()
    {
        var full = await Call("kb_read", """{"path":"docs/knowledge/naming.md"}""");
        Assert.Contains("PascalCase", full["content"]!.GetValue<string>());
        Assert.False(full["truncated"]!.GetValue<bool>());
        var section = (await Call("kb_read", """{"path":"docs/knowledge/naming.md","heading":"Tests"}"""))["content"]!.GetValue<string>();
        Assert.Contains("underscores", section);
        Assert.DoesNotContain("PascalCase", section);
        Assert.DoesNotContain("Misc", section);
        Assert.Contains("No heading", (await Call("kb_read", """{"path":"docs/knowledge/naming.md","heading":"Nope"}"""))["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Read_truncates_and_says_so()
    {
        var big = await Call("kb_read", """{"path":"docs/knowledge/big.md"}""");
        Assert.True(big["truncated"]!.GetValue<bool>());
        Assert.Equal(KbToolConnector.DefaultMaxReadChars, big["content"]!.GetValue<string>().Length);
    }

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("docs/knowledge/../../secret.txt")]
    public async Task Read_rejects_a_path_that_escapes_the_root(string path)
    {
        var output = await Call("kb_read", new JsonObject { ["path"] = path }.ToJsonString());
        Assert.Contains("escapes", output["error"]!.GetValue<string>());
        Assert.Null(output["content"]);
    }

    [Fact]
    public async Task Read_of_a_missing_file_is_a_clear_error()
    {
        var output = await Call("kb_read", """{"path":"docs/knowledge/missing.md"}""");
        Assert.Contains("No knowledge base file", output["error"]!.GetValue<string>());
    }

    private void WriteSkills()
    {
        var project = Path.Combine(_temp, "project");
        File.WriteAllText(Path.Combine(project, "docs", "knowledge", "release.md"),
            "---\ntitle: Release the app\nkind: skill\n---\n# Release the app\nShips a release.\n\nFULL-SKILL-STEPS run the script.\n");
        var asset = Path.Combine(project, ".claude", "skills", "deploy", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(asset)!);
        File.WriteAllText(asset, "---\nname: deploy-app\ndescription: Deploys the app\n---\nFULL-ASSET-STEPS deploy carefully.\n");
    }

    private ToolRegistry ProjectRegistry(string repoAssets)
    {
        var registry = new ToolRegistry();
        registry.AddConnector(KbToolConnector.ForProject(Path.Combine(_temp, "project"), new AutopilotConfig { RepoAssets = repoAssets },
            Path.Combine(_temp, "idx2", "kb.db"), _store, "302"));
        return registry;
    }

    private static async Task<JsonNode> Call(ToolRegistry registry, string tool, string json)
    {
        var result = await registry.InvokeAsync(tool, JsonNode.Parse(json));
        Assert.True(result.Succeeded, result.Message);
        return result.Output!;
    }

    [Theory]
    [InlineData("""{"path":"Release the app"}""")]
    [InlineData("""{"name":"Release the app"}""")]
    [InlineData("""{"path":"release THE app"}""")]
    public async Task Read_loads_a_knowledge_base_skill_by_its_name(string json)
    {
        WriteSkills();
        var output = await Call("kb_read", json);
        Assert.Null(output["error"]);
        Assert.Equal("docs/knowledge/release.md", output["path"]!.GetValue<string>());
        Assert.Contains("FULL-SKILL-STEPS", output["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task Read_loads_a_repository_asset_skill_by_name_from_its_source_file_when_the_project_opted_in()
    {
        WriteSkills();
        var output = await Call(ProjectRegistry(RepoAssets.RulesAndSkills), "kb_read", """{"name":"deploy-app"}""");
        Assert.Null(output["error"]);
        Assert.Equal(".claude/skills/deploy/SKILL.md", output["path"]!.GetValue<string>());
        Assert.Contains("FULL-ASSET-STEPS", output["content"]!.GetValue<string>());

        var notOptedIn = await Call(ProjectRegistry(RepoAssets.None), "kb_read", """{"name":"deploy-app"}""");
        Assert.Contains("No skill named 'deploy-app'", notOptedIn["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Read_of_an_unknown_skill_name_is_a_clear_error()
    {
        WriteSkills();
        var output = await Call("kb_read", """{"name":"no-such-skill"}""");
        Assert.Contains("No skill named 'no-such-skill'", output["error"]!.GetValue<string>());
        Assert.Null(output["content"]);
        Assert.Contains("needs a path or a skill name", (await Call("kb_read", "{}"))["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Read_by_path_works_as_before_when_skills_exist()
    {
        WriteSkills();
        foreach (var registry in new[] { _registry, ProjectRegistry(RepoAssets.RulesAndSkills) })
        {
            var full = await Call(registry, "kb_read", """{"path":"docs/knowledge/naming.md"}""");
            Assert.Equal("docs/knowledge/naming.md", full["path"]!.GetValue<string>());
            Assert.Contains("PascalCase", full["content"]!.GetValue<string>());
            var backslash = await Call(registry, "kb_read", """{"path":"docs\\knowledge\\naming.md"}""");
            Assert.Contains("PascalCase", backslash["content"]!.GetValue<string>());
            var section = (await Call(registry, "kb_read", """{"path":"docs/knowledge/naming.md","heading":"Tests"}"""))["content"]!.GetValue<string>();
            Assert.Contains("underscores", section);
            Assert.DoesNotContain("PascalCase", section);
            var skillByPath = await Call(registry, "kb_read", """{"path":"docs/knowledge/release.md"}""");
            Assert.Contains("FULL-SKILL-STEPS", skillByPath["content"]!.GetValue<string>());
            Assert.Contains("No knowledge base file", (await Call(registry, "kb_read", """{"path":"docs/knowledge/missing.md"}"""))["error"]!.GetValue<string>());
            Assert.Contains("escapes", (await Call(registry, "kb_read", """{"path":"../secret.txt"}"""))["error"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task Propose_stores_a_pending_proposal_and_leaves_files_unchanged()
    {
        _registry.Enable("kb_propose");
        var before = Snapshot();
        var output = await Call("kb_propose", """{"kind":"NewEntry","targetPath":"docs/knowledge/new.md","content":"# New","reason":"found it"}""");
        Assert.Equal(before, Snapshot());
        Assert.False(File.Exists(Path.Combine(_temp, "project", "docs", "knowledge", "new.md")));
        var stored = Assert.Single(_store.List());
        Assert.Equal(output["id"]!.GetValue<long>(), stored.Id);
        Assert.Equal(KbProposalStatus.Pending, stored.Status);
        Assert.Equal(["300"], stored.SourceTaskIds);
    }

    [Fact]
    public async Task Duplicate_proposal_gets_a_clear_result()
    {
        _registry.Enable("kb_propose");
        const string json = """{"kind":"NewEntry","targetPath":"docs/knowledge/new.md","content":"# New"}""";
        await Call("kb_propose", json);
        var again = await Call("kb_propose", json);
        Assert.Contains("already proposed or rejected", again["error"]!.GetValue<string>());
        Assert.Single(_store.List());
    }

    [Fact]
    public void Implementer_and_triage_prompts_tell_the_agent_to_search_the_knowledge_base_first()
    {
        foreach (var role in new[] { AgentRole.Implementer, AgentRole.Triage })
        {
            var prompt = PromptLibrary.SystemPrompt(role);
            Assert.Contains("kb_search", prompt);
            Assert.Contains("before you ask a question or guess a convention", prompt);
        }
    }

    // Home entries (ADR 0129): the home folder is always a temporary one, never the real profile.
    private void HomeConnector(bool enabled, out string home, bool projectOverride = false)
    {
        var root = Path.Combine(_temp, "hproject");
        var kb = Path.Combine(root, "docs", "knowledge");
        Directory.CreateDirectory(kb);
        File.WriteAllText(Path.Combine(kb, "own.md"), "---\ntitle: Own\nkind: note\n---\n# Own\nProject text.\n");
        if (projectOverride)
        {
            Directory.CreateDirectory(Path.Combine(kb, "rules"));
            File.WriteAllText(Path.Combine(kb, "rules", "x.md"), "---\ntitle: Project X\nkind: rule\n---\n# Project X\nProject rule wins.\n");
        }

        home = Path.Combine(_temp, "homefolder");
        Directory.CreateDirectory(Path.Combine(home, "knowledge", "rules"));
        File.WriteAllText(Path.Combine(home, "knowledge", "rules", "x.md"), "---\ntitle: Home X\nkind: rule\n---\n# Home X\nHome rule zebrafish.\n");
        var registry = new ToolRegistry();
        registry.AddConnector(new KbToolConnector(root, null, Path.Combine(_temp, "hidx", "kb.db"), _store, "301", homeEnabled: enabled, homeFolder: home));
        _homeRegistry = registry;
    }

    private ToolRegistry _homeRegistry = new();

    private async Task<(bool Ok, JsonNode? Out)> HomeCall(string tool, string json)
    {
        var r = await _homeRegistry.InvokeAsync(tool, JsonNode.Parse(json));
        return (r.Succeeded, r.Output);
    }

    [Fact]
    public async Task Kb_read_returns_a_home_entry_and_list_and_search_include_it()
    {
        HomeConnector(true, out var home);
        var before = File.ReadAllText(Path.Combine(home, "knowledge", "rules", "x.md"));

        var read = (await HomeCall("kb_read", """{"path":"home/rules/x.md"}""")).Out!;
        Assert.Equal("home/rules/x.md", (string?)read["path"]);
        Assert.Contains("Home rule zebrafish", (string?)read["content"]);

        var list = (await HomeCall("kb_list", "{}")).Out!["entries"]!.AsArray().Select(e => (string?)e!["path"]).ToList();
        Assert.Contains("home/rules/x.md", list);
        Assert.Contains("docs/knowledge/own.md", list);

        var hits = (await HomeCall("kb_search", """{"query":"zebrafish"}""")).Out!["hits"]!.AsArray();
        Assert.Equal("home/rules/x.md", (string?)hits[0]!["path"]);

        Assert.Equal(before, File.ReadAllText(Path.Combine(home, "knowledge", "rules", "x.md")));
    }

    [Fact]
    public async Task A_non_empty_folder_entry_is_read_and_found_and_an_empty_one_never_is()
    {
        HomeConnector(true, out _);
        var folder = Path.Combine(_temp, "knowledge-folder");
        Directory.CreateDirectory(Path.Combine(folder, "rules"));
        File.WriteAllText(Path.Combine(folder, "rules", "x.md"), "---\ntitle: Folder X\nkind: rule\n---\nFolder rule narwhal.\n");
        File.WriteAllText(Path.Combine(folder, "empty.md"), string.Empty);
        File.WriteAllText(Path.Combine(folder, "blank.md"), "  \n ");
        var registry = new ToolRegistry();
        registry.AddConnector(new KbToolConnector(Path.Combine(_temp, "hproject"), null, Path.Combine(_temp, "fidx", "kb.db"), _store, "302", homeFolder: Path.Combine(_temp, "homefolder"), knowledgeFolder: folder));

        async Task<JsonNode> Run(string tool, string json) => (await registry.InvokeAsync(tool, JsonNode.Parse(json))).Output!;

        Assert.Contains("narwhal", (string?)(await Run("kb_read", """{"path":"folder/rules/x.md"}"""))["content"]);
        Assert.NotNull((string?)(await Run("kb_read", """{"path":"folder/empty.md"}"""))["error"]);
        Assert.NotNull((string?)(await Run("kb_read", """{"path":"folder/blank.md"}"""))["error"]);
        Assert.NotNull((string?)(await Run("kb_read", """{"path":"folder/../homefolder/knowledge/rules/x.md"}"""))["error"]);
        var paths = (await Run("kb_list", "{}"))["entries"]!.AsArray().Select(e => (string?)e!["path"]).ToList();
        Assert.Contains("folder/rules/x.md", paths);
        Assert.DoesNotContain("folder/empty.md", paths);
        Assert.Equal("folder/rules/x.md", (string?)(await Run("kb_search", """{"query":"narwhal"}"""))["hits"]![0]!["path"]);
        // The folder entry wins over the home entry at the same key (rules/x.md).
        Assert.DoesNotContain("home/rules/x.md", paths);
    }

    [Fact]
    public async Task An_opted_out_project_does_not_see_home_entries()
    {
        HomeConnector(false, out _);
        var read = (await HomeCall("kb_read", """{"path":"home/rules/x.md"}""")).Out!;
        Assert.NotNull((string?)read["error"]);
        Assert.DoesNotContain(
            (await HomeCall("kb_list", "{}")).Out!["entries"]!.AsArray(), e => ((string?)e!["path"])!.StartsWith("home/", StringComparison.Ordinal));
        Assert.Empty((await HomeCall("kb_search", """{"query":"zebrafish"}""")).Out!["hits"]!.AsArray());
    }

    [Fact]
    public async Task A_project_entry_at_the_same_relative_path_wins_over_the_home_entry()
    {
        HomeConnector(true, out _, projectOverride: true);
        var read = (await HomeCall("kb_read", """{"path":"home/rules/x.md"}""")).Out!;
        Assert.Contains("Project rule wins", (string?)read["content"]);
        Assert.DoesNotContain(
            (await HomeCall("kb_list", "{}")).Out!["entries"]!.AsArray(), e => (string?)e!["path"] == "home/rules/x.md");
        Assert.Empty((await HomeCall("kb_search", """{"query":"zebrafish"}""")).Out!["hits"]!.AsArray());
    }

    [Fact]
    public async Task A_home_path_cannot_leave_the_home_folder()
    {
        HomeConnector(true, out _);
        File.WriteAllText(Path.Combine(_temp, "outside.md"), "# outside");
        var read = (await HomeCall("kb_read", """{"path":"home/../../outside.md"}""")).Out!;
        Assert.NotNull((string?)read["error"]);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task ForProject_reads_the_home_setting(bool home, int expected)
    {
        HomeConnector(true, out var folder);
        var registry = new ToolRegistry();
        registry.AddConnector(KbToolConnector.ForProject(Path.Combine(_temp, "hproject"), new AutopilotConfig { Home = home },
            Path.Combine(_temp, "i2", "kb.db"), _store, "302", homeFolder: folder));
        var result = await registry.InvokeAsync("kb_list", JsonNode.Parse("{}"));
        Assert.Equal(expected, result.Output!["entries"]!.AsArray().Count(e => ((string?)e!["path"])!.StartsWith("home/", StringComparison.Ordinal)));
    }
}
