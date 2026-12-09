using System.Net;
using System.Text.Json;
using Autopilot.Core.Config;

namespace Autopilot.Web.Tests;

/// <summary>Task 923: the Workspace group of the Knowledge page (the home folder of ADR 0129) and its place in "What the agents get".</summary>
public sealed class KnowledgeHomeApiTests
{
    private const string Base = "/api/projects/demo/kb";

    private static string HomeFolder(UiFixture ui) => Path.Combine(ui.Workspace.Root, "home");

    private static void WriteHome(UiFixture ui, string relative, string text)
    {
        var file = Path.Combine(HomeFolder(ui), relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private static async Task<UiFixture> WithHomeAsync()
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        WriteHome(ui, "AGENTS.md", "---\ntitle: My style\nkind: context\n---\nAlways write short sentences.\n");
        WriteHome(ui, "knowledge/rules/naming.md", "---\ntitle: Naming\nkind: rule\nalways: true\n---\nName things after what they do.\n");
        return ui;
    }

    private static async Task<string> AgentContextAsync(UiFixture ui)
    {
        var (status, body) = await ui.GetAsync($"{Base}/entry?path=system/agent-context");
        Assert.Equal(HttpStatusCode.OK, status);
        return body.GetProperty("markdown").GetString()!;
    }

    [Fact]
    public async Task The_tree_has_a_workspace_group_with_the_folder_the_hash_and_the_home_entries()
    {
        await using var ui = await WithHomeAsync();

        var (status, body) = await ui.GetAsync($"{Base}/tree");

        Assert.Equal(HttpStatusCode.OK, status);
        var group = body.GetProperty("workspace");
        Assert.Equal(HomeFolder(ui), group.GetProperty("folder").GetString());
        Assert.Matches("^[0-9a-f]{12}$", group.GetProperty("hash").GetString()!);
        Assert.Equal(JsonValueKind.Null, group.GetProperty("warning").ValueKind);
        Assert.Equal(["home/AGENTS.md", "home/rules/naming.md"], group.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("path").GetString()));
    }

    [Fact]
    public async Task Without_a_home_folder_the_group_is_empty_and_nothing_is_created()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (_, body) = await ui.GetAsync($"{Base}/tree");

        var group = body.GetProperty("workspace");
        Assert.False(group.GetProperty("exists").GetBoolean());
        Assert.Empty(group.GetProperty("entries").EnumerateArray());
        Assert.False(Directory.Exists(HomeFolder(ui)));
    }

    [Fact]
    public async Task A_home_entry_opens_with_its_folder_and_is_edited_in_its_file_without_a_pull_request()
    {
        await using var ui = await WithHomeAsync();
        var (status, loaded) = await ui.GetAsync($"{Base}/entry?path=home/rules/naming.md");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Naming", loaded.GetProperty("title").GetString());
        Assert.Equal(Path.Combine(HomeFolder(ui), "knowledge", "rules", "naming.md"), loaded.GetProperty("home").GetProperty("file").GetString());

        var (put, saved) = await ui.SendAsync(HttpMethod.Put, $"{Base}/entry", new
        {
            path = "home/rules/naming.md", title = "Naming", kind = "rule", always = true, markdown = "Use plain words.\n",
            version = loaded.GetProperty("version").GetString(),
        });

        Assert.Equal(HttpStatusCode.OK, put);
        Assert.Contains("Use plain words.", File.ReadAllText(Path.Combine(HomeFolder(ui), "knowledge", "rules", "naming.md")));
        Assert.NotEqual(loaded.GetProperty("version").GetString(), saved.GetProperty("version").GetString());
        Assert.False(saved.TryGetProperty("update", out _));
    }

    [Fact]
    public async Task A_stale_version_and_a_path_outside_the_home_folder_are_refused()
    {
        await using var ui = await WithHomeAsync();

        var (stale, _) = await ui.SendAsync(HttpMethod.Put, $"{Base}/entry", new { path = "home/AGENTS.md", title = "X", kind = "context", markdown = "x", version = "deadbeef" });
        var (outside, _) = await ui.SendAsync(HttpMethod.Post, $"{Base}/entry", new { path = "home/../escape.md", title = "X", kind = "note", markdown = "x" });
        var (index, _) = await ui.SendAsync(HttpMethod.Post, $"{Base}/entry", new { path = "home/CLAUDE.md", title = "X", kind = "note", markdown = "x" });

        Assert.Equal(HttpStatusCode.Conflict, stale);
        Assert.Equal(HttpStatusCode.BadRequest, outside);
        Assert.Equal(HttpStatusCode.BadRequest, index);
        Assert.False(File.Exists(Path.Combine(ui.Workspace.Root, "escape.md")));
    }

    [Fact]
    public async Task What_the_agents_get_lists_the_home_entries_with_their_source_and_the_hash()
    {
        await using var ui = await WithHomeAsync();

        var text = await AgentContextAsync(ui);

        Assert.Contains("| Naming (`home/rules/naming.md`) - workspace home folder |", text);
        Assert.Contains(HomeFolder(ui), text);
        Assert.Matches("content hash `[0-9a-f]{12}`", text);
    }

    [Fact]
    public async Task A_project_with_home_false_gets_no_home_entries()
    {
        await using var ui = await WithHomeAsync();
        var data = ui.Workspace.ProjectFolder("demo");
        ConfigLoader.Save(ConfigLoader.Load(ui.RepoFolder, data) with { Home = false }, ui.RepoFolder, data);

        var text = await AgentContextAsync(ui);

        Assert.DoesNotContain("home/rules/naming.md", text);
        Assert.Contains("\"home\": false", text);
        // The folder is still Autopilot's own and stays listed and editable on the page.
        var (_, tree) = await ui.GetAsync($"{Base}/tree");
        Assert.Equal(2, tree.GetProperty("workspace").GetProperty("entries").GetArrayLength());
    }
}
