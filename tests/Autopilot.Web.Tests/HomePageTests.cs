using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// The workspace's "Needs you" list (#/needs): runs wwwroot/js/home.js in Node against a fake DOM and fake fetch
/// (tests/Autopilot.Web.Tests/js/home-harness.mjs). Without Node the checks cannot run and each test returns.
/// </summary>
public sealed class HomePageTests
{
    private static JsonElement? Run(string scenario)
    {
        var harness = KnowledgePageTests.Find("tests", "Autopilot.Web.Tests", "js", "home-harness.mjs");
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
    public void Mixed_projects_give_one_row_per_item_with_one_right_action_and_a_failed_project_gets_an_error_line()
    {
        if (Run("mixed") is not { } r) return;
        var rows = r.GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(3, rows.Length);
        string Field(JsonElement e, string n) => e.GetProperty(n).GetString()!;
        Assert.Equal(["Alpha", "Alpha", "Beta"], rows.Select(x => Field(x, "project")));
        Assert.Equal(["paused", "question", "parked"], rows.Select(x => Field(x, "kind")));
        Assert.Equal(["resume", "answer", "retry"], rows.Select(x => Field(x, "action")));
        Assert.Equal("#/p/a/inbox", Field(rows[1], "href"));
        Assert.All(rows, x => Assert.Equal(1, x.GetProperty("buttons").GetInt32()));

        var posts = r.GetProperty("posts").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Contains("POST /projects/a/pool/resume", posts);
        Assert.Contains("POST /projects/b/pool/parked/12/unpark", posts);

        var errors = r.GetProperty("errors").EnumerateArray().ToArray();
        Assert.Single(errors);
        Assert.Equal("c", errors[0].GetProperty("project").GetString());
        Assert.Contains("Gamma", errors[0].GetProperty("text").GetString());
        Assert.False(r.GetProperty("empty").GetBoolean());
    }

    [Fact]
    public void Decisions_answered_today_are_a_link_to_that_projects_inbox()
    {
        if (Run("mixed") is not { } r) return;
        var decisions = r.GetProperty("decisions").EnumerateArray().ToArray();
        Assert.Single(decisions);
        Assert.Equal("a", decisions[0].GetProperty("project").GetString());
        Assert.Equal("#/p/a/inbox", decisions[0].GetProperty("href").GetString());
        Assert.Contains("2 master decisions", decisions[0].GetProperty("text").GetString());
    }

    [Fact]
    public void An_empty_workspace_shows_the_empty_state_with_a_link_to_the_projects()
    {
        if (Run("empty") is not { } r) return;
        Assert.Equal(0, r.GetProperty("rows").GetInt32());
        Assert.Contains("Nothing waits for you", r.GetProperty("text").GetString());
        Assert.Equal("#/projects", r.GetProperty("link").GetString());
    }
}
