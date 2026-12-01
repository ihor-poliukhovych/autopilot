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
    private static JsonElement? Run(string scenario)
    {
        var harness = KnowledgePageTests.Find("tests", "Autopilot.Web.Tests", "js", "projectswitch-harness.mjs");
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
        Assert.Equal(["Dev Autopilot", "Shop"], items.Select(i => i.GetProperty("name").GetString()!).ToArray());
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
        Assert.True(r.GetProperty("ctrlK").GetBoolean());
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
        Assert.Equal(["Dev Autopilot", "Shop", "Blog"], Names("none"));
        Assert.Equal(["Blog", "Shop", "Dev Autopilot"], Names("both"));
        Assert.Equal(["Shop", "Blog", "Dev Autopilot"], Names("again"));
        Assert.Equal(["Dev Autopilot", "Shop", "Blog"], Names("bad"));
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
    public void Rows_carry_the_source_and_the_counters_and_a_missing_count_is_zero()
    {
        if (Run("counts") is not { } r) return;
        var items = r.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(["local", "azure", "local"], items.Select(i => i.GetProperty("source").GetString()!).ToArray());
        Assert.Equal([2, 3, 0], items.Select(i => i.GetProperty("inbox").GetInt32()).ToArray());
        Assert.Equal([1, 0, 0], items.Select(i => i.GetProperty("running").GetInt32()).ToArray());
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

    [Fact]
    public void The_header_has_a_button_and_add_project_is_a_button_below_a_divider_not_an_option()
    {
        var html = WwwrootFiles.Read("index.html");
        Assert.DoesNotContain("<select id=\"project-switch\"", html);
        var js = WwwrootFiles.Read("js/projectswitch.js");
        Assert.Contains("class: 'ps-btn'", js);
        Assert.Contains("role: 'listbox'", js);
        Assert.Contains("'aria-selected'", js);
        Assert.Contains("append(list, h('hr', { class: 'ps-divider' }), add)", js);
        Assert.Contains("h('button', { type: 'button', class: 'ps-add'", js);
    }
}
