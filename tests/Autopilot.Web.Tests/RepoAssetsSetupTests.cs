using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Autopilot.Core.Config;

namespace Autopilot.Web.Tests;

/// <summary>The repository-assets block: the draft value, saving it, the detected files and the switch rules (js in Node).</summary>
public sealed class RepoAssetsSetupTests
{
    private static object DraftWith(UiFixture ui, string? repoAssets, string key = "demo", string[]? repoAssetFiles = null) => new
    {
        key,
        displayName = "Demo",
        repositoryFolder = ui.RepoFolder,
        baseBranch = "main",
        buildCommand = "make",
        testCommand = "make test",
        writablePaths = new[] { "src/**" },
        riskPaths = new[] { "**/*.csproj" },
        taskSource = "local",
        ado = new { },
        repoAssets,
        repoAssetFiles,
    };

    private static AutopilotConfig Config(UiFixture ui, string key = "demo") => ConfigLoader.Load(ui.RepoFolder, ui.Workspace.ProjectFolder(key));

    [Fact]
    public async Task The_mcp_servers_section_lists_the_servers_of_the_file_and_the_listed_ones_it_lacks()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        File.WriteAllText(Path.Combine(ui.RepoFolder, ".mcp.json"), """{ "mcpServers": { "logs": { "command": "logs-server" }, "db": { "command": "db" } } }""");
        ConfigLoader.Save(new AutopilotConfig
        {
            Mcp = [new McpServerAccess { Server = "gone", Tools = new Dictionary<string, IReadOnlyList<string>> { ["triage"] = ["get"] } }],
        }, ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));

        var (status, view) = await ui.GetAsync("/api/projects/demo/mcp-servers");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["db", "logs"], view.GetProperty("servers").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["gone"], view.GetProperty("missing").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(McpServerAccess.Steps, view.GetProperty("steps").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void A_new_draft_defaults_to_none()
    {
        Assert.Equal("none", new ProjectDraft().RepoAssets);
        Assert.Equal("none", ProjectDraft.FromConfig(new AutopilotConfig(), "k", "K", "C:/r", "local").RepoAssets);
    }

    [Fact]
    public async Task Create_without_a_value_writes_none_and_the_draft_carries_it()
    {
        await using var ui = new UiFixture();
        var created = await ui.CreateProjectAsync();
        Assert.Equal("none", created.GetProperty("repoAssets").GetString());
        Assert.Equal(RepoAssets.None, Config(ui).RepoAssets);
    }

    [Theory]
    [InlineData("rules")]
    [InlineData("rules+skills")]
    public async Task Create_writes_the_chosen_value(string value)
    {
        await using var ui = new UiFixture();
        var (status, body) = await ui.PostAsync("/api/projects", DraftWith(ui, value));
        Assert.True(status == HttpStatusCode.Created, body.ToString());
        Assert.Equal(value, Config(ui).RepoAssets);
    }

    [Theory]
    [InlineData("rules")]
    [InlineData("rules+skills")]
    [InlineData("none")]
    public async Task Save_writes_the_value_and_settings_load_it_back(string value)
    {
        await using var ui = new UiFixture();
        await ui.PostAsync("/api/projects", DraftWith(ui, "rules"));
        var (status, body) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/setup", DraftWith(ui, value));
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        Assert.Equal(value, Config(ui).RepoAssets);
        var (_, loaded) = await ui.GetAsync("/api/projects/demo/setup");
        Assert.Equal(value, loaded.GetProperty("repoAssets").GetString());
    }

    [Theory]
    [InlineData("skills")]
    [InlineData("all")]
    [InlineData("mcp")]
    public async Task Create_and_save_refuse_a_value_outside_the_three_with_a_clear_message(string value)
    {
        await using var ui = new UiFixture();
        var (createStatus, createBody) = await ui.PostAsync("/api/projects", DraftWith(ui, value));
        Assert.Equal(HttpStatusCode.BadRequest, createStatus);
        Assert.Contains($"repoAssets is \"{value}\". Use one of: none, rules, rules+skills.", createBody.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Empty(new Autopilot.Core.Workspace.ProjectRegistry(ui.Workspace).List());

        await ui.CreateProjectAsync();
        var (saveStatus, saveBody) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/setup", DraftWith(ui, value));
        Assert.Equal(HttpStatusCode.BadRequest, saveStatus);
        Assert.Contains("Use one of: none, rules, rules+skills.", saveBody.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal(RepoAssets.None, Config(ui).RepoAssets);
    }

    [Fact]
    public async Task Detected_assets_are_listed_by_group_with_paths_sizes_the_warning_and_a_locked_mcp_group()
    {
        await using var ui = new UiFixture();
        File.WriteAllText(Path.Combine(ui.RepoFolder, "CLAUDE.md"), "12345");
        Directory.CreateDirectory(Path.Combine(ui.RepoFolder, ".claude", "skills", "x"));
        File.WriteAllText(Path.Combine(ui.RepoFolder, ".claude", "skills", "x", "SKILL.md"), "abc");
        File.WriteAllText(Path.Combine(ui.RepoFolder, ".claude", "settings.json"), "{}");
        File.WriteAllText(Path.Combine(ui.RepoFolder, ".mcp.json"), "{ }");

        var (status, body) = await ui.PostAsync("/api/wizard/repo-assets", new { folder = ui.RepoFolder });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(RepoAssets.PromptInjectionWarning, body.GetProperty("warning").GetString());
        Assert.False(body.GetProperty("isEmpty").GetBoolean());
        var groups = body.GetProperty("groups").EnumerateArray().ToList();
        Assert.Equal(["RulesAndInstructions", "SkillsAndCommands", "McpConfigAndSettings"], groups.Select(g => g.GetProperty("group").GetString()!));
        Assert.Equal(["rules", "skills", "mcp"], groups.Select(g => g.GetProperty("switch").GetString()!));
        Assert.Equal([false, false, true], groups.Select(g => g.GetProperty("locked").GetBoolean()));

        string Files(int i) => string.Join(";", groups[i].GetProperty("files").EnumerateArray().Select(f => f.GetProperty("relativePath").GetString() + "=" + f.GetProperty("sizeBytes").GetInt64()));
        Assert.Equal("CLAUDE.md=5", Files(0));
        Assert.Equal(".claude/skills/x/SKILL.md=3", Files(1));
        Assert.Equal(".claude/settings.json=2;.mcp.json=3", Files(2));

        // The settings page reads the same list for a registered project.
        await ui.CreateProjectAsync();
        var (projectStatus, project) = await ui.GetAsync("/api/projects/demo/repo-assets");
        Assert.Equal(HttpStatusCode.OK, projectStatus);
        Assert.Equal(body.GetProperty("groups").GetRawText(), project.GetProperty("groups").GetRawText());
    }

    [Fact]
    public async Task A_repository_without_assets_is_empty()
    {
        await using var ui = new UiFixture();
        var (status, body) = await ui.PostAsync("/api/wizard/repo-assets", new { folder = ui.RepoFolder });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("isEmpty").GetBoolean());
        Assert.All(body.GetProperty("groups").EnumerateArray(), g => Assert.Empty(g.GetProperty("files").EnumerateArray()));
        Assert.Equal(RepoAssets.PromptInjectionWarning, body.GetProperty("warning").GetString());
    }

    [Fact]
    public async Task A_missing_folder_is_refused()
    {
        await using var ui = new UiFixture();
        var (status, _) = await ui.PostAsync("/api/wizard/repo-assets", new { folder = Path.Combine(ui.RepoFolder, "nope") });
        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    // ---- the switches (js/repoassets-model.js) in Node; nothing runs on a machine without Node ----

    private static JsonElement? Eval(string expression)
    {
        var module = new Uri(WwwrootFiles.FullPath("js/repoassets-model.js")).AbsoluteUri;
        var script = $"import * as m from '{module}'; console.log(JSON.stringify({expression}));";
        ProcessStartInfo info = new("node") { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add("--input-type=module");
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add(script);
        Process? started;
        try { started = Process.Start(info); }
        catch (System.ComponentModel.Win32Exception) { return null; }

        using var process = started ?? throw new InvalidOperationException("node did not start");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return JsonDocument.Parse(output).RootElement.Clone();
    }

    [Fact]
    public void Switches_are_off_by_default_and_map_to_the_three_values()
    {
        var result = Eval("""
            [m.switchesFor('none'), m.switchesFor(undefined), m.switchesFor('rules'), m.switchesFor('rules+skills'),
             m.valueFor({ rules: true, skills: false }), m.valueFor({ rules: true, skills: true }), m.valueFor({ rules: false, skills: false })]
            """);
        if (result is null) return;
        var r = result.Value.EnumerateArray().ToList();
        Assert.Equal("""{"rules":false,"skills":false,"mcp":false}""", r[0].GetRawText());
        Assert.Equal("""{"rules":false,"skills":false,"mcp":false}""", r[1].GetRawText());
        Assert.Equal("""{"rules":true,"skills":false,"mcp":false}""", r[2].GetRawText());
        Assert.Equal("""{"rules":true,"skills":true,"mcp":false}""", r[3].GetRawText());
        Assert.Equal("rules", r[4].GetString());
        Assert.Equal("rules+skills", r[5].GetString());
        Assert.Equal("none", r[6].GetString());
    }

    [Fact]
    public void Skills_on_turns_rules_on_rules_off_turns_skills_off_and_mcp_stays_locked()
    {
        var result = Eval("""
            (() => {
              const off = m.switchesFor('none');
              const skills = m.toggle(off, 'skills', true);
              const rulesOff = m.toggle(skills, 'rules', false);
              const mcp = m.toggle(off, 'mcp', true);
              return [m.valueFor(skills), skills.rules, m.valueFor(rulesOff), rulesOff.skills, mcp.mcp, m.valueFor(mcp), m.valueFor(m.toggle(off, 'rules', true))];
            })()
            """);
        if (result is null) return;
        Assert.Equal("""["rules+skills",true,"none",false,false,"none","rules"]""", result.Value.GetRawText());
    }

    [Fact]
    public void Empty_view_and_sizes()
    {
        var result = Eval("[m.isEmpty({ groups: [{ files: [] }, { files: [] }] }), m.isEmpty({ groups: [{ files: [{ relativePath: 'CLAUDE.md', sizeBytes: 5 }] }] }), m.formatSize(512), m.formatSize(1536), m.groupSize({ files: [{ sizeBytes: 2 }, { sizeBytes: 3 }] })]");
        if (result is null) return;
        Assert.Equal("""[true,false,"512 B","1.5 KB",5]""", result.Value.GetRawText());
    }

    [Fact]
    public void The_block_shows_the_warning_locks_the_mcp_switch_and_is_on_both_pages_in_the_compact_style()
    {
        var block = WwwrootFiles.Read("js/repoassets.js");
        Assert.Contains("view.warning", block, StringComparison.Ordinal);
        Assert.Contains("disabled: locked || empty", block, StringComparison.Ordinal);
        Assert.Contains("if (!locked)", block, StringComparison.Ordinal);
        Assert.Contains("class: 'ra-empty muted'", block, StringComparison.Ordinal);
        Assert.Contains("draft.repoAssets = valueFor(state)", block, StringComparison.Ordinal);

        Assert.Contains("repoAssetsBlock(draft, { folder: draft.repositoryFolder })", WwwrootFiles.Read("js/wizard.js"), StringComparison.Ordinal);
        Assert.Contains("repoAssetsBlock(draft, { projectKey: key })", WwwrootFiles.Read("js/settings.js"), StringComparison.Ordinal);

        // Compact style: token sizes and colours only, no raw colours.
        var css = WwwrootFiles.Read("app.css");
        var start = css.IndexOf("/* Repository assets block", StringComparison.Ordinal);
        Assert.True(start >= 0, "repo assets section missing");
        var end = css.IndexOf("/* Settings page", start, StringComparison.Ordinal);
        var section = css[start..end];
        Assert.Contains("font-size: var(--fs-body)", section, StringComparison.Ordinal);
        Assert.Contains("min-height: var(--h-control)", section, StringComparison.Ordinal);
        Assert.Contains("border-radius: var(--radius-control)", section, StringComparison.Ordinal);
        Assert.DoesNotMatch("#[0-9a-fA-F]{3,6}\\b", section);
    }

    [Fact]
    public void A_new_draft_selects_no_file_and_the_files_round_trip_through_the_config()
    {
        Assert.Empty(new ProjectDraft().RepoAssetFiles);
        var config = new AutopilotConfig { RepoAssetFiles = [".claude/rules/a.md"] };
        var draft = ProjectDraft.FromConfig(config, "k", "K", "C:/r", "local");
        Assert.Equal([".claude/rules/a.md"], draft.RepoAssetFiles);
        var saved = (draft with { RepoAssetFiles = [".claude\\rules\\b.md", ".claude/rules/b.md", " "] }).ApplyTo(new AutopilotConfig());
        Assert.Equal([".claude/rules/b.md"], saved.RepoAssetFiles);
    }

    [Fact]
    public async Task Selected_files_are_saved_and_listed_with_size_and_source()
    {
        await using var ui = new UiFixture();
        Directory.CreateDirectory(Path.Combine(ui.RepoFolder, ".claude", "rules"));
        File.WriteAllText(Path.Combine(ui.RepoFolder, ".claude", "rules", "style.md"), "1234");
        var (status, body) = await ui.PostAsync("/api/projects", DraftWith(ui, "none", repoAssetFiles: [".claude/rules/style.md"]));
        Assert.True(status == HttpStatusCode.Created, body.ToString());
        Assert.Equal([".claude/rules/style.md"], Config(ui).RepoAssetFiles);
        Assert.Equal(RepoAssets.None, Config(ui).RepoAssets);

        var (_, listed) = await ui.GetAsync("/api/projects/demo/repo-assets");
        var file = listed.GetProperty("groups").EnumerateArray().First().GetProperty("files").EnumerateArray().Single();
        Assert.Equal(4, file.GetProperty("sizeBytes").GetInt64());
        Assert.Equal("Rules and instructions", file.GetProperty("source").GetString());
    }

    [Fact]
    public void File_selection_helpers_toggle_one_file_and_name_missing_ones()
    {
        var result = Eval("""
            (() => {
              const view = { groups: [{ files: [{ relativePath: 'a.md' }] }] };
              const on = m.toggleFile(['a.md'], 'b.md', true);
              return [on, m.toggleFile(on, 'a.md', false), m.toggleFile(['a.md'], 'a.md', true), m.missingFiles(on, view)];
            })()
            """);
        if (result is null) return;
        Assert.Equal("""[["a.md","b.md"],["b.md"],["a.md"],["b.md"]]""", result.Value.GetRawText());
    }
}
