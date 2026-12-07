using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>The Ctrl+K command palette (task 675): its model runs in Node, plus checks on the wiring and the style block.</summary>
public sealed class CommandPaletteTests
{
    private static JsonElement? Run(string scenario)
    {
        var harness = KnowledgePageTests.Find("tests", "Autopilot.Web.Tests", "js", "commandpalette-harness.mjs");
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

    private static string[] Strings(JsonElement e) => e.EnumerateArray().Select(x => x.GetString()!).ToArray();

    [Fact]
    public void Ctrl_K_and_Meta_K_open_the_palette_and_Alt_P_and_Ctrl_Shift_K_do_not()
    {
        if (Run("shortcut") is not { } r) return;
        Assert.True(r.GetProperty("ctrlK").GetBoolean());
        Assert.True(r.GetProperty("metaK").GetBoolean());
        Assert.False(r.GetProperty("altP").GetBoolean());
        Assert.False(r.GetProperty("ctrlShiftK").GetBoolean());
        Assert.False(r.GetProperty("ctrlAltK").GetBoolean());
        Assert.False(r.GetProperty("plainK").GetBoolean());
        Assert.True(r.GetProperty("switcherAltP").GetBoolean());
        Assert.False(r.GetProperty("switcherCtrlK").GetBoolean());
    }

    [Fact]
    public void A_task_matches_on_its_number_title_branch_pr_and_label_ignoring_case()
    {
        if (Run("match") is not { } r) return;
        Assert.Equal(["675"], Strings(r.GetProperty("exact")));
        Assert.Equal(["675"], Strings(r.GetProperty("bare")));
        Assert.Equal(["67", "670", "672", "675"], Strings(r.GetProperty("prefix")));
        Assert.Equal(["675"], Strings(r.GetProperty("upper")));
        Assert.Equal(["670"], Strings(r.GetProperty("titleWords")));
        Assert.Equal(["455"], Strings(r.GetProperty("branch")));
        Assert.Equal(["670"], Strings(r.GetProperty("pr")));
        Assert.Equal(["670"], Strings(r.GetProperty("prBare")));
        Assert.Equal(["512"], Strings(r.GetProperty("label")));
        Assert.Equal(["675"], Strings(r.GetProperty("labelCase")));
        Assert.Equal(["512", "455"], Strings(r.GetProperty("login")));
        Assert.Empty(Strings(r.GetProperty("none")));
        Assert.Empty(Strings(r.GetProperty("empty")));
    }

    [Fact]
    public void Ranking_puts_the_exact_number_first_then_the_number_prefix_then_title_branch_pr_and_label()
    {
        if (Run("match") is not { } r) return;
        var ranks = r.GetProperty("prefixRows").EnumerateArray().Select(x => (x[0].GetString(), x[1].GetInt32())).ToArray();
        Assert.Equal(("67", 0), ranks[0]);
        Assert.All(ranks.Skip(1), x => Assert.Equal(1, x.Item2));
        // login: the title match (#512) comes before the branch match (#455).
        Assert.Equal(["512", "455"], Strings(r.GetProperty("login")));
    }

    [Fact]
    public void A_row_has_its_link_branch_pr_labels_state_badge_and_marks_the_part_that_matched()
    {
        if (Run("match") is not { } r) return;
        var row = r.GetProperty("row675");
        Assert.Equal("#/p/dev/tasks/675", row.GetProperty("href").GetString());
        Assert.Equal("autopilot/675", row.GetProperty("branch").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("pr").ValueKind);
        Assert.Equal(["ui", "proposal"], Strings(row.GetProperty("labels")));
        Assert.Equal(["PR #241"], r.GetProperty("row670pr").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.Equal(["#67"], Strings(r.GetProperty("marked")));
        Assert.Equal(["slow"], Strings(r.GetProperty("titleMarked")));
        var badges = r.GetProperty("badges");
        Assert.Equal("Merged", badges.GetProperty("670").GetProperty("text").GetString());
        Assert.Equal("ok", badges.GetProperty("670").GetProperty("kind").GetString());
        Assert.Equal("Running", badges.GetProperty("672").GetProperty("text").GetString());
        Assert.Equal("run", badges.GetProperty("672").GetProperty("kind").GetString());
        Assert.Equal("Waits on you", badges.GetProperty("675").GetProperty("text").GetString());
        Assert.Equal("warn", badges.GetProperty("675").GetProperty("kind").GetString());
        Assert.Equal("Not triaged", badges.GetProperty("67").GetProperty("text").GetString());
    }

    [Fact]
    public void At_most_eight_task_rows_are_shown()
    {
        if (Run("limit") is not { } r) return;
        Assert.Equal(8, r.GetProperty("count").GetInt32());
        Assert.Equal("100", r.GetProperty("first").GetString());
        Assert.Equal("107", r.GetProperty("last").GetString());
    }

    [Fact]
    public void Groups_come_in_the_order_Tasks_Actions_Pages_Projects_and_an_empty_group_is_not_drawn()
    {
        if (Run("groups") is not { } r) return;
        Assert.Equal(["actions", "pages", "projects"], Strings(r.GetProperty("emptyQuery")));
        Assert.Equal(["tasks", "actions"], Strings(r.GetProperty("typed")));
        Assert.Equal(["tasks", "actions", "pages", "projects"], Strings(r.GetProperty("typedAll")));
        Assert.Equal(["pages"], Strings(r.GetProperty("pageOnly")));
        Assert.Equal(["Inbox", "Tasks", "Pipeline", "Pool", "Automations", "Knowledge", "Decisions", "Settings"],
            r.GetProperty("pages").EnumerateArray().Select(x => x[0].GetString()!).ToArray());
        Assert.Equal("#/p/dev/pool", r.GetProperty("pages").EnumerateArray().Select(x => x).First(x => x[0].GetString() == "Pool")[1].GetString());
        var projects = r.GetProperty("projectsRows").EnumerateArray().ToArray();
        Assert.Equal(["Autopilot", "Shop"], projects.Select(x => x[0].GetString()!).ToArray());
        Assert.Equal([true, false], projects.Select(x => x[1].GetBoolean()).ToArray());
        Assert.Equal(["shop-site"], Strings(r.GetProperty("projectFilter")));
        Assert.Equal("Search tasks by #number, title, branch, PR or label", r.GetProperty("placeholder").GetString());
    }

    [Fact]
    public void While_tasks_load_or_fail_only_the_Tasks_group_says_so_and_pages_and_actions_still_show()
    {
        if (Run("groups") is not { } r) return;
        var loading = r.GetProperty("loading").EnumerateArray().ToArray();
        Assert.Equal("tasks", loading[0][0].GetString());
        Assert.True(loading[0][1].GetBoolean());
        Assert.Equal(["actions", "pages", "projects"], Strings(r.GetProperty("loadingEmptyQuery")));
        var error = r.GetProperty("error").EnumerateArray().ToArray();
        Assert.Equal("tasks", error[0][0].GetString());
        Assert.True(error[0][1].GetBoolean());
        Assert.Contains("Settings", Strings(r.GetProperty("pagesStillWorkOnError")));
    }

    [Fact]
    public void Actions_follow_the_pool_state_the_task_source_and_the_query()
    {
        if (Run("actions") is not { } r) return;
        Assert.Equal(["New task", "Pause the pool"], Strings(r.GetProperty("running")));
        Assert.Equal(["New task", "Resume the pool"], Strings(r.GetProperty("paused")));
        Assert.Equal(["New task"], Strings(r.GetProperty("stopped")));
        Assert.Equal(["New task"], Strings(r.GetProperty("unknown")));
        Assert.Equal(["Pause the pool"], Strings(r.GetProperty("azure"))); // no New task for a tracker project; the pool actions stay
        Assert.Equal(["New task \"login\""], Strings(r.GetProperty("fill")));
        Assert.Equal("login form", r.GetProperty("fillRow").GetString());
        Assert.Empty(Strings(r.GetProperty("pageName")));
        Assert.Equal(["Pause the pool"], Strings(r.GetProperty("poolWord")));
        Assert.Equal(["Resume the pool"], Strings(r.GetProperty("pausedPoolWord")));
    }

    [Fact]
    public void Triage_is_offered_only_for_a_task_number_that_exists_and_says_Re_triage_when_it_was_triaged()
    {
        if (Run("actions") is not { } r) return;
        Assert.Equal(["New task \"#672\"", "Triage #672"], Strings(r.GetProperty("triage")));
        Assert.Equal(["New task \"675\"", "Re-triage #675"], Strings(r.GetProperty("retriage")));
        Assert.Equal(["New task \"#9999\""], Strings(r.GetProperty("triageMissing")));
        Assert.Equal(["New task \"675\""], Strings(r.GetProperty("triageNotLoaded")));
        Assert.Equal(["Triage #672"], Strings(r.GetProperty("triageAzure")));
        Assert.Equal("672", r.GetProperty("triageRow").GetString());
    }

    [Fact]
    public void Outside_a_project_the_palette_shows_only_projects_and_searches_projects()
    {
        if (Run("outside") is not { } r) return;
        Assert.Equal(["projects"], Strings(r.GetProperty("groups")));
        Assert.Equal("Search projects", r.GetProperty("placeholder").GetString());
        Assert.Empty(Strings(r.GetProperty("typedGroups")));
        Assert.True(r.GetProperty("typedEmpty").GetBoolean());
        Assert.Equal("Nothing matches \"#675\".", r.GetProperty("typedText").GetString());
        Assert.Equal(["shop-site"], Strings(r.GetProperty("some")));
    }

    [Fact]
    public void With_no_match_the_palette_says_so_gives_a_hint_and_still_offers_New_task()
    {
        if (Run("empty") is not { } r) return;
        Assert.True(r.GetProperty("empty").GetBoolean());
        Assert.Equal("Nothing matches \"qqqq\".", r.GetProperty("text").GetString());
        Assert.Contains("branch", r.GetProperty("hint").GetString());
        Assert.Equal(["New task \"qqqq\""], Strings(r.GetProperty("rows")));
        Assert.True(r.GetProperty("azureEmpty").GetBoolean());
        Assert.False(r.GetProperty("tasksEmpty").GetBoolean());
    }

    [Fact]
    public void The_palette_is_wired_once_in_app_js_and_its_styles_use_the_cp_prefix_and_a_dialog()
    {
        var app = WwwrootFiles.Read("js/app.js");
        Assert.Contains("import { commandPalette } from './commandpalette.js'", app);
        Assert.Equal(1, app.Split("commandPalette({").Length - 1);
        var palette = WwwrootFiles.Read("js/commandpalette.js");
        Assert.Contains("h('dialog'", palette);
        Assert.Contains("showModal()", palette);
        Assert.Contains("role: 'combobox'", palette);
        Assert.Contains("role: 'listbox'", palette);
        Assert.Contains("'aria-activedescendant'", palette);
        Assert.Contains("/pool/pause", palette);
        Assert.DoesNotContain("now: true", palette);
        var css = WwwrootFiles.Read("app.css");
        Assert.Contains("/* ---- Command palette", css);
        Assert.Contains(".cp-row.on { background: var(--sel); box-shadow: inset 2px 0 0 var(--blue); }", css);
    }
}
