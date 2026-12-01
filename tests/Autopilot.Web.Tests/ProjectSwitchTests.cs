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
