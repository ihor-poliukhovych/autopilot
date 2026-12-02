using System.Net;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>The System group (generated pages) and the starter entries of the Knowledge page.</summary>
public sealed class KnowledgeSystemApiTests
{
    private const string Base = "/api/projects/demo/kb";

    private static string[] Systems =>
        ["system/agent-roles", "system/commands-and-paths", "system/pipeline", "system/agent-context", "system/integrations-and-tools"];

    private static async Task<string> PageAsync(UiFixture ui, string path)
    {
        var (status, body) = await ui.GetAsync($"{Base}/entry?path={path}");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("generated").GetBoolean());
        Assert.Equal("system", body.GetProperty("kind").GetString());
        Assert.Equal("generated", body.GetProperty("tags")[0].GetString());
        Assert.True(body.GetProperty("source").GetProperty("route").GetString()!.Length > 0);
        return body.GetProperty("markdown").GetString()!;
    }

    [Fact]
    public async Task The_tree_lists_the_five_system_pages_and_writes_nothing()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, body) = await ui.GetAsync($"{Base}/tree");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(Systems, body.GetProperty("system").EnumerateArray().Select(e => e.GetProperty("path").GetString()));
        Assert.False(Directory.Exists(Path.Combine(ui.RepoFolder, "docs")));
    }

    [Fact]
    public async Task Agent_roles_page_shows_prompt_model_tools_commands_and_limit_of_each_role_and_the_pool_master()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var text = await PageAsync(ui, "system/agent-roles");

        foreach (var heading in new[] { "## Triage", "## Implementer", "## Reviewer", "## Pool master" }) Assert.Contains(heading, text);
        Assert.Contains("- Tools: `Read`, `Grep`, `Glob`, `Edit`, `Write`, `Bash`", text);
        Assert.Contains("`dotnet build`", text);
        Assert.Contains("- Tool-call limit: 40", text);
        Assert.Contains("built-in default", text);
    }

    [Fact]
    public async Task Commands_and_paths_page_shows_the_project_settings()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var text = await PageAsync(ui, "system/commands-and-paths");

        Assert.Contains("- Build: `make`", text);
        Assert.Contains("- Test: `make test`", text);
        Assert.Contains("- Writable paths: `src/**`", text);
        Assert.Contains("`**/*.csproj`", text);
        Assert.Contains("- Overlap mode: off", text);
        Assert.Contains("- Merge mode: human", text);
        Assert.Contains("- Trust level: ask", text);
        Assert.Contains("at most 6", text);
    }

    [Fact]
    public async Task Pipeline_page_lists_every_step_of_the_pipeline_in_use_with_what_it_may_change()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var text = await PageAsync(ui, "system/pipeline");

        Assert.Contains("**Simple**", text);
        Assert.Contains("| Implement | Implementer run | Files in the writable paths: src/**. |", text);
        Assert.Contains("| Gate | Gate: build and tests |", text);
        Assert.Contains("| Publish | Publish |", text);
    }

    [Fact]
    public async Task What_the_agents_get_lists_an_always_entry_with_its_size_and_follows_the_files()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var file = Path.Combine(ui.RepoFolder, "docs", "knowledge", "style.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "---\ntitle: Coding style\nkind: rule\nalways: true\n---\n" + new string('x', 400));

        var text = await PageAsync(ui, "system/agent-context");

        Assert.Contains("| Coding style (`docs/knowledge/style.md`) | 100 |", text);

        File.Delete(file);
        Assert.DoesNotContain("Coding style", await PageAsync(ui, "system/agent-context"));
    }

    [Fact]
    public async Task Integrations_page_lists_the_modules_and_the_knowledge_tools()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var text = await PageAsync(ui, "system/integrations-and-tools");

        Assert.Contains("- Work item source: `local`", text);
        Assert.Contains("`kb_search`", text);
        Assert.Contains("`kb_propose`", text);
    }

    [Fact]
    public async Task An_unknown_system_page_is_404_and_a_system_path_cannot_be_written()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await ui.GetAsync($"{Base}/entry?path=system/nothing")).Status);
        var (status, _) = await ui.SendAsync(HttpMethod.Post, $"{Base}/entry", new { path = "system/pipeline.md", title = "X", kind = "note", markdown = "x" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task Starters_are_created_once_and_appear_in_the_tree_by_kind()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, body) = await ui.PostAsync($"{Base}/starters");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(10, body.GetProperty("created").GetArrayLength());
        var (_, tree) = await ui.GetAsync($"{Base}/tree");
        var kinds = new List<string>();
        void Walk(JsonElement n)
        {
            if (n.GetProperty("type").GetString() == "entry") kinds.Add(n.GetProperty("kind").GetString()!);
            foreach (var c in n.GetProperty("children").EnumerateArray()) Walk(c);
        }

        foreach (var root in tree.GetProperty("roots").EnumerateArray()) Walk(root);
        Assert.Equal(4, kinds.Count(k => k == "rule"));
        Assert.Equal(2, kinds.Count(k => k == "skill"));
        Assert.Equal(2, kinds.Count(k => k == "adr"));
        Assert.Single(kinds, "glossary");
        Assert.Single(kinds, "context");

        var again = await ui.PostAsync($"{Base}/starters");
        Assert.Equal(0, again.Body.GetProperty("created").GetArrayLength());
    }

    [Fact]
    public async Task A_second_call_never_overwrites_an_edit_and_never_brings_back_a_deleted_entry()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.PostAsync($"{Base}/starters");
        var edited = Path.Combine(ui.RepoFolder, "docs", "knowledge", "rules", "who-may-merge.md");
        var deleted = Path.Combine(ui.RepoFolder, "docs", "knowledge", "glossary", "project-terms.md");
        File.WriteAllText(edited, "---\ntitle: Who may merge\nkind: rule\n---\nOnly Anna.\n");
        File.Delete(deleted);

        var (_, body) = await ui.PostAsync($"{Base}/starters");

        Assert.Equal(0, body.GetProperty("created").GetArrayLength());
        Assert.Contains("Only Anna.", File.ReadAllText(edited));
        Assert.False(File.Exists(deleted));
    }

    [Fact]
    public async Task A_file_a_person_made_first_is_kept_and_the_other_starters_are_still_created()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var mine = Path.Combine(ui.RepoFolder, "docs", "knowledge", "context", "project-context.md");
        Directory.CreateDirectory(Path.GetDirectoryName(mine)!);
        File.WriteAllText(mine, "---\ntitle: Project context\nkind: context\n---\nMine.\n");

        var (_, body) = await ui.PostAsync($"{Base}/starters");

        Assert.Equal(9, body.GetProperty("created").GetArrayLength());
        Assert.Contains("Mine.", File.ReadAllText(mine));
    }
}
