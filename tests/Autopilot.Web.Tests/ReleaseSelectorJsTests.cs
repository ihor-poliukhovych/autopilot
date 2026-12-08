using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>The release selector's rules (task 198), run in Node: the options, the default and the remembered choice, the address.</summary>
public sealed class ReleaseSelectorJsTests
{
    private static JsonElement? Run(string scenario)
    {
        var harness = KnowledgePageTests.Find("tests", "Autopilot.Web.Tests", "js", "release-harness.mjs");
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
    public void The_options_list_releases_then_no_release_when_some_tasks_have_none_then_all()
    {
        if (Run("options") is not { } r) return;
        var options = r.GetProperty("options").EnumerateArray().ToArray();
        Assert.Equal(["7.14", "7.15", "none", "all"], options.Select(o => o.GetProperty("value").GetString()!).ToArray());
        Assert.Equal(["7.14 (shipped)", "7.15 (current)", "No release", "All releases"], options.Select(o => o.GetProperty("label").GetString()!).ToArray());
        Assert.Equal(5, options[1].GetProperty("count").GetInt32());
        Assert.Equal(["7.14", "7.15", "all"], r.GetProperty("noneLeft").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.Equal(["none", "all"], r.GetProperty("empty").EnumerateArray().Select(x => x.GetString()!).ToArray());
    }

    [Fact]
    public void The_choice_defaults_to_the_current_release_is_remembered_per_project_and_survives_a_dead_store()
    {
        if (Run("choice") is not { } r) return;
        Assert.Equal("7.15", r.GetProperty("first").GetString());
        Assert.Equal("7.14", r.GetProperty("remembered").GetString());
        Assert.Equal("7.15", r.GetProperty("otherProject").GetString());
        Assert.Equal("7.15", r.GetProperty("gone").GetString());
        Assert.Equal("none", r.GetProperty("none").GetString());
        Assert.Equal("7.15", r.GetProperty("noneUnavailable").GetString());
        Assert.Equal("all", r.GetProperty("all").GetString());
        Assert.Equal("all", r.GetProperty("withoutReleases").GetString());
        Assert.Equal("all", r.GetProperty("noInfo").GetString());
        Assert.Equal("7.15", r.GetProperty("blocked").GetString());
    }

    [Fact]
    public void The_switcher_counts_use_the_remembered_choice_or_the_current_release()
    {
        if (Run("counts") is not { } r) return;
        Assert.Equal("current", r.GetProperty("unset").GetString());
        Assert.Equal("none", r.GetProperty("saved").GetString());
        Assert.Equal("current", r.GetProperty("other").GetString());
        Assert.Equal("current", r.GetProperty("blocked").GetString());
        Assert.Equal("/api/projects/a/counts?release=none", r.GetProperty("url").GetString());
    }

    [Fact]
    public void The_settings_form_checks_what_the_server_checks_and_sends_trimmed_values()
    {
        if (Run("settings") is not { } r) return;
        Assert.Empty(r.GetProperty("clean").EnumerateArray());
        Assert.True(r.GetProperty("untouched").GetBoolean());
        var blank = string.Join('\n', r.GetProperty("blank").EnumerateArray().Select(p => p.GetString()));
        Assert.Contains("short name", blank, StringComparison.Ordinal);
        Assert.Contains("branch", blank, StringComparison.Ordinal);
        var bad = string.Join('\n', r.GetProperty("bad").EnumerateArray().Select(p => p.GetString()));
        Assert.Contains("used twice", bad, StringComparison.Ordinal);
        Assert.Contains("Only one release can be current", bad, StringComparison.Ordinal);
        Assert.Contains("end date is before", bad, StringComparison.Ordinal);
        Assert.Contains("not a defined release", bad, StringComparison.Ordinal);
        Assert.Empty(r.GetProperty("ok").EnumerateArray());
        var payload = r.GetProperty("payload");
        var second = payload.GetProperty("items")[1];
        Assert.Equal("release/7.15", second.GetProperty("branch").GetString());
        Assert.Equal("P\\7.15", second.GetProperty("iteration").GetString());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("start").ValueKind);
        Assert.Equal("7.15", payload.GetProperty("defaultForNewTasks").GetString());
        Assert.True(r.GetProperty("changed").GetBoolean());
        Assert.Equal(0, r.GetProperty("emptyView").GetProperty("items").GetArrayLength());
    }

    [Fact]
    public void The_settings_form_shows_and_sends_the_branch_pattern_and_keeps_discovered_releases_out_of_the_saved_list()
    {
        if (Run("pattern") is not { } r) return;
        Assert.Equal("release/*", r.GetProperty("shown").GetString());
        Assert.Equal(["7.14"], r.GetProperty("saved").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.Equal(["2026.2"], r.GetProperty("discovered").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.Equal("release/*", r.GetProperty("payload").GetProperty("branchPattern").GetString());
        Assert.Equal(JsonValueKind.Null, r.GetProperty("cleared").GetProperty("branchPattern").ValueKind);
        Assert.Contains("exactly one", string.Join('\n', r.GetProperty("noStar").EnumerateArray().Select(x => x.GetString())), StringComparison.Ordinal);
        Assert.Contains("not a valid", string.Join('\n', r.GetProperty("spaced").EnumerateArray().Select(x => x.GetString())), StringComparison.Ordinal);
        Assert.Equal("", r.GetProperty("emptyView").GetString());
    }

    [Fact]
    public void All_releases_adds_nothing_to_an_address_so_a_project_without_releases_sends_the_same_requests()
    {
        if (Run("url") is not { } r) return;
        Assert.Equal("/p/x/tasks", r.GetProperty("all").GetString());
        Assert.Equal("/p/x/tasks", r.GetProperty("unset").GetString());
        Assert.Equal("/p/x/tasks?release=7.15", r.GetProperty("one").GetString());
        Assert.Equal("/p/x/pool?fresh=true&release=7.15%20beta", r.GetProperty("withQuery").GetString());
        Assert.Equal("/p/x/inbox?release=none", r.GetProperty("none").GetString());
    }
}
