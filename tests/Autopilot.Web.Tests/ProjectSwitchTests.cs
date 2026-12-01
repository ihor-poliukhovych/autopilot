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
