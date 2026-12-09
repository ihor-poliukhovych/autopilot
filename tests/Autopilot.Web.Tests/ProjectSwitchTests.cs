using Autopilot.Core;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>The header project switcher (#195): its model in Node, and the markup it replaces the select with.</summary>
public sealed class ProjectSwitchTests
{
    private static JsonElement? Run(string scenario, string file = "projectswitch-harness.mjs")
    {
        var harness = KnowledgePageTests.Find("tests", "Autopilot.Web.Tests", "js", file);
        var js = KnowledgePageTests.Find("src", "Autopilot.Web", "wwwroot", "js");
        var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        foreach (var arg in new[] { harness, scenario, js }) info.ArgumentList.Add(arg);
        Process process;
        try { process = Process.Start(info)!; }
        catch (Win32Exception) { return null; }
        using (process)
        {
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, error.Result);
            return JsonDocument.Parse(output).RootElement.Clone();
        }
    }

    [Fact]
    public void The_list_has_no_placeholder_and_marks_only_the_current_project_by_display_name()
    {
        if (Run("items") is not { } r) return;
        var items = r.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(["Autopilot", "Shop"], items.Select(i => i.GetProperty("name").GetString()!).ToArray());
        Assert.Equal([false, true], items.Select(i => i.GetProperty("current").GetBoolean()).ToArray());
        Assert.Equal("S", items[1].GetProperty("initial").GetString());
        Assert.Equal("Shop", r.GetProperty("label").GetString());
        Assert.DoesNotContain("Choose", r.GetProperty("none").GetString()!);
    }

    [Fact]
    public void Arrows_move_Enter_picks_Esc_closes_a_shortcut_opens_and_the_choice_is_remembered()
    {
        if (Run("keys") is not { } r) return;
        Assert.Equal(1, r.GetProperty("down").GetProperty("move").GetInt32());
        Assert.Equal(0, r.GetProperty("wrap").GetProperty("move").GetInt32());
        Assert.Equal(2, r.GetProperty("up").GetProperty("move").GetInt32());
        Assert.Equal(0, r.GetProperty("first").GetProperty("move").GetInt32());
        Assert.Equal(1, r.GetProperty("enter").GetProperty("pick").GetInt32());
        Assert.Equal(JsonValueKind.Null, r.GetProperty("enterNone").ValueKind);
        Assert.True(r.GetProperty("esc").GetProperty("close").GetBoolean());
        Assert.Equal(JsonValueKind.Null, r.GetProperty("other").ValueKind);
        Assert.False(r.GetProperty("ctrlK").GetBoolean()); // Ctrl+K opens the command palette now (task 675)
        Assert.False(r.GetProperty("metaK").GetBoolean());
        Assert.True(r.GetProperty("altP").GetBoolean());
        Assert.False(r.GetProperty("plainK").GetBoolean());
        Assert.Equal("shop-site", r.GetProperty("remembered").GetString());
        Assert.Equal(JsonValueKind.Null, r.GetProperty("forgotten").ValueKind);
    }

    [Fact]
    public void Recently_used_projects_are_listed_first_and_unused_ones_keep_their_order()
    {
        if (Run("recent") is not { } r) return;
        string[] Names(string p) => r.GetProperty(p).EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(["Autopilot", "Shop", "Blog"], Names("none"));
        Assert.Equal(["Blog", "Shop", "Autopilot"], Names("both"));
        Assert.Equal(["Shop", "Blog", "Autopilot"], Names("again"));
        Assert.Equal(["Autopilot", "Shop", "Blog"], Names("bad"));
    }

    [Fact]
    public void Search_shows_only_above_five_projects_and_filters_the_list_by_name()
    {
        if (Run("search") is not { } r) return;
        string[] Names(string p) => r.GetProperty(p).EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.False(r.GetProperty("five").GetBoolean());
        Assert.True(r.GetProperty("six").GetBoolean());
        Assert.False(r.GetProperty("two").GetBoolean());
        Assert.Equal(6, Names("all").Length);
        Assert.Equal(["Beta", "Zeta"], Names("filtered"));
        Assert.Empty(Names("none"));
    }

    [Fact]
    public void Rows_carry_the_source_and_the_counters_and_a_missing_count_is_loading()
    {
        if (Run("counts") is not { } r) return;
        var items = r.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(["local", "azure", "local"], items.Select(i => i.GetProperty("source").GetString()!).ToArray());
        Assert.Equal([2, 3, -1], items.Select(i => i.GetProperty("inbox").ValueKind == System.Text.Json.JsonValueKind.Null ? -1 : i.GetProperty("inbox").GetInt32()).ToArray()); // not read yet: loading, not 0
        Assert.Equal([1, 0, -1], items.Select(i => i.GetProperty("running").ValueKind == System.Text.Json.JsonValueKind.Null ? -1 : i.GetProperty("running").GetInt32()).ToArray());
    }

    [Fact]
    public async Task The_counts_endpoint_matches_the_inbox_waiting_and_the_running_tasks_of_the_state()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var (_, empty) = await ui.GetAsync("/api/projects/demo/counts");
        Assert.Equal(0, empty.GetProperty("inbox").GetInt32());
        Assert.Equal(0, empty.GetProperty("running").GetInt32());

        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.Add("asks");   // 1
        tasks.Add("runs");   // 2
        tasks.Add("runs too"); // 3
        var triage = new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));
        await triage.SaveAsync(LocalTaskWorkItemSource.ToItem(tasks.Get(1)!),
            new TriageResult(TriageLabel.NeedsHuman, "Which? (A) a, (B) b.", [], RiskLevel.Low, ["a", "b"], 0), CancellationToken.None);
        var state = new PoolStateStore(ui.Workspace, "demo");
        var t0 = DateTimeOffset.UtcNow;
        state.SetSlot("2", "running", "slot 1", t0);
        state.SetSlot("3", "running", "slot 2", t0);
        state.Beat(4242, DateTimeOffset.UtcNow);
        ui.AliveProcesses.Add(4242);

        var (_, body) = await ui.GetAsync("/api/projects/demo/counts");
        var (_, inbox) = await ui.GetAsync("/api/projects/demo/inbox");
        var (_, list) = await ui.GetAsync("/api/projects/demo/tasks");

        Assert.Equal(inbox.GetArrayLength(), body.GetProperty("inbox").GetInt32());
        Assert.Equal(1, body.GetProperty("inbox").GetInt32());
        Assert.Equal(list.GetProperty("poolRunning").EnumerateObject().Count(), body.GetProperty("running").GetInt32());
        Assert.Equal(2, body.GetProperty("running").GetInt32());
    }

    private static readonly string Dom = "projectswitch-dom-harness.mjs";

    [Fact]
    public void The_popover_toggles_aria_expanded_marks_the_current_row_and_Esc_returns_focus_to_the_button()
    {
        Assert.DoesNotContain("<select id=\"project-switch\"", WwwrootFiles.Read("index.html"));
        if (Run("popover", Dom) is not { } r) return;
        Assert.Equal("false", r.GetProperty("closedExpanded").GetString());
        Assert.True(r.GetProperty("closedHidden").GetBoolean());
        Assert.Equal("true", r.GetProperty("openExpanded").GetString());
        Assert.False(r.GetProperty("openHidden").GetBoolean());
        Assert.Equal("dialog", r.GetProperty("haspopup").GetString());
        Assert.Equal("dialog", r.GetProperty("role").GetString());
        Assert.Equal("listbox", r.GetProperty("listRole").GetString());
        var rows = r.GetProperty("checks").EnumerateArray().ToArray();
        Assert.Equal(["Autopilot", "Shop", "Blog"], rows.Select(x => x.GetProperty("name").GetString()!).ToArray());
        Assert.Equal(["false", "true", "false"], rows.Select(x => x.GetProperty("selected").GetString()!).ToArray());
        Assert.Equal(["", "✓", ""], rows.Select(x => x.GetProperty("check").GetString()!).ToArray());
        Assert.Equal("shop-site", r.GetProperty("focusedOnOpen").GetString());
        Assert.Equal("blog", r.GetProperty("afterDown").GetString());
        Assert.Equal(["blog"], r.GetProperty("pickedByEnter").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.True(r.GetProperty("closedByEnter").GetBoolean());
        Assert.True(r.GetProperty("escHidden").GetBoolean());
        Assert.Equal("false", r.GetProperty("escExpanded").GetString());
        Assert.True(r.GetProperty("escFocus").GetBoolean());
        Assert.DoesNotContain("Choose", r.GetProperty("placeholder").GetString()!);
    }

    [Fact]
    public void One_project_that_never_answers_does_not_keep_the_other_rows_loading()
    {
        if (Run("slowcount", Dom) is not { } r) return;
        var rows = r.GetProperty("shown").EnumerateArray().Select(x => x.EnumerateArray().Select(v => v.GetString()!).ToArray()).ToArray();
        Assert.Equal(["dev", "4", "1"], rows[0]);
        Assert.Equal(["shop-site", "…", "…"], rows[1]);
        Assert.Equal(["blog", "5", "1"], rows[2]);
    }

    [Fact]
    public void Add_project_is_a_button_below_a_divider_and_not_a_list_option()
    {
        if (Run("popover", Dom) is not { } r) return;
        Assert.False(r.GetProperty("addInList").GetBoolean());
        Assert.Equal("BUTTON", r.GetProperty("addIsButton").GetString());
        var parts = r.GetProperty("dividerBeforeAdd").GetString()!.Split('|');
        Assert.Equal(["ps-list", "ps-legend", "ps-divider", "ps-add"], parts);
    }

    [Fact]
    public void The_keyboard_shortcut_opens_and_closes_the_popover()
    {
        if (Run("shortcut", Dom) is not { } r) return;
        Assert.False(r.GetProperty("ctrlKOpened").GetBoolean());
        Assert.True(r.GetProperty("opened").GetBoolean());
        Assert.True(r.GetProperty("closedAgain").GetBoolean());
    }

    [Fact]
    public void A_bare_start_goes_to_the_remembered_project_and_any_other_address_stays()
    {
        if (Run("startup", Dom) is not { } r) return;
        Assert.Equal(JsonValueKind.Null, r.GetProperty("none").ValueKind);
        Assert.Equal("#/p/shop-site/inbox", r.GetProperty("bare").GetString());
        Assert.Equal(JsonValueKind.Null, r.GetProperty("withHash").ValueKind);
        Assert.Equal(JsonValueKind.Null, r.GetProperty("gone").ValueKind);
        Assert.Contains("startRedirect(location.hash, localStorage, state.projects)", WwwrootFiles.Read("js/app.js"));
    }

    [Fact]
    public async Task Renaming_changes_only_the_display_name_and_the_switcher_list_shows_it()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var (status, body) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/name", new { displayName = "  Autopilot  " });
        Assert.Equal(System.Net.HttpStatusCode.OK, status);
        Assert.Equal("Autopilot", body.GetProperty("displayName").GetString());
        Assert.Equal("demo", body.GetProperty("key").GetString());
        var (_, list) = await ui.GetAsync("/api/projects");
        Assert.Equal("Autopilot", list[0].GetProperty("displayName").GetString());
        var (bad, _) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/name", new { displayName = "  " });
        Assert.NotEqual(System.Net.HttpStatusCode.OK, bad);
    }

    [Fact]
    public async Task The_old_product_name_is_renamed_to_Autopilot_at_start_and_other_names_are_kept()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync("old");
        await ui.CreateProjectAsync("mine");
        var registry = new Autopilot.Core.Workspace.ProjectRegistry(ui.Workspace);
        registry.Update("old", new Autopilot.Core.Workspace.ProjectUpdate(DisplayName: "Dev Autopilot"));
        registry.Update("mine", new Autopilot.Core.Workspace.ProjectUpdate(DisplayName: "My shop"));
        Assert.Equal(["old"], registry.RenameLegacyDisplayNames());
        Assert.Equal("Autopilot", registry.Get("old")!.DisplayName);
        Assert.Equal("My shop", registry.Get("mine")!.DisplayName);
        Assert.Empty(registry.RenameLegacyDisplayNames());
    }

    [Fact]
    public void Project_settings_have_a_rename_field_that_saves_to_the_name_endpoint()
    {
        var js = WwwrootFiles.Read("js/settings.js");
        Assert.Contains("id: 'project-display-name'", js);
        Assert.Contains("put(`${base(key)}/name`, { displayName: name })", js);
        Assert.DoesNotContain("Save name", js, StringComparison.Ordinal); // #859: the rename is saved by the one Save of the bar
        Assert.Contains("'data-action': 'save-settings'", js);
    }
}
