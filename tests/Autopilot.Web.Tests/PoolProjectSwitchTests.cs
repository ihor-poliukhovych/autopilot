using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// #624: switching the project resets the Pool page. Each test runs one scenario of js/pool-switch-harness.mjs in Node:
/// the real pool.js for project "alpha" (full of numbers), then for "beta" (no history), with the router's generation,
/// cleanup and the scope guard of projectscope.js in between. Without Node the tests fail.
/// </summary>
public sealed class PoolProjectSwitchTests
{
    private static JsonElement Run(string scenario)
    {
        var harness = KnowledgePageTests.Find("tests", "Autopilot.Web.Tests", "js", "pool-switch-harness.mjs");
        var js = KnowledgePageTests.Find("src", "Autopilot.Web", "wwwroot", "js");
        var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        foreach (var arg in new[] { harness, scenario, js }) info.ArgumentList.Add(arg);
        Process process;
        try { process = Process.Start(info)!; }
        catch (Win32Exception e) { throw new Xunit.Sdk.XunitException("Node is required to run the Pool switch checks and was not found: " + e.Message); }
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
    public void After_a_switch_nothing_of_the_previous_project_stays_and_the_empty_state_shows()
    {
        var r = Run("switch");
        Assert.True(r.GetProperty("alpha").GetProperty("hasDone").GetBoolean());
        Assert.True(r.GetProperty("alpha").GetProperty("queue").GetBoolean());
        Assert.Empty(r.GetProperty("leaks").EnumerateArray());
        Assert.True(r.GetProperty("nothing").GetBoolean());
        Assert.Contains("Nothing has run in this project yet", r.GetProperty("nothingText").GetString());
        // the counters, the progress and the running slots are gone, not zeroed
        Assert.True(r.GetProperty("tilesHidden").GetBoolean());
        Assert.True(r.GetProperty("progressHidden").GetBoolean());
        Assert.True(r.GetProperty("slotsHidden").GetBoolean());
        Assert.DoesNotContain("Alpha", r.GetProperty("queue").GetString());
        Assert.Contains("The pool is empty", r.GetProperty("queue").GetString());
        Assert.Contains("Nothing has run yet", r.GetProperty("events").GetString());
        Assert.Contains("Stop at usage80 % (not active: no usage source)", r.GetProperty("facts").GetString());
        Assert.DoesNotContain("77", r.GetProperty("facts").GetString());
        Assert.False(r.GetProperty("pauseBanner").GetBoolean());
        Assert.False(r.GetProperty("showsAlpha").GetBoolean());
    }

    [Fact]
    public void A_late_answer_for_the_old_project_is_ignored_after_the_switch()
    {
        var r = Run("late");
        Assert.False(r.GetProperty("alphaSettled").GetBoolean());
        Assert.Empty(r.GetProperty("leaks").EnumerateArray());
        Assert.Empty(r.GetProperty("page").EnumerateArray());
        Assert.True(r.GetProperty("nothing").GetBoolean());
    }

    [Fact]
    public void The_timer_of_the_old_project_stops_and_only_the_new_project_is_read_again()
    {
        var r = Run("timers");
        Assert.Equal(0, r.GetProperty("alphaReads").GetInt32());
        Assert.True(r.GetProperty("betaReads").GetInt32() > 0);
    }

    [Fact]
    public void An_open_dialog_of_the_old_project_is_closed_by_the_switch()
    {
        var r = Run("dialogs");
        Assert.Equal(1, r.GetProperty("open").GetInt32());
        Assert.Equal(0, r.GetProperty("after").GetInt32());
        Assert.Empty(r.GetProperty("leaks").EnumerateArray());
    }

    [Fact]
    public void The_scope_guard_drops_old_project_reads_and_cancels_them_but_lets_writes_counts_and_new_reads_through()
    {
        var r = Run("guard");
        var settled = r.GetProperty("settled");
        Assert.False(settled.TryGetProperty("oldRead", out _));
        Assert.True(r.GetProperty("oldAborted").GetBoolean());
        Assert.StartsWith("ok:", settled.GetProperty("write").GetString());
        Assert.StartsWith("ok:", settled.GetProperty("counts").GetString());
        Assert.StartsWith("ok:", settled.GetProperty("newRead").GetString());
    }

    [Fact]
    public void The_app_router_installs_the_guard_and_enters_every_route_and_closes_the_old_dialog()
    {
        var app = WwwrootFiles.Read("js/app.js");
        Assert.Contains("installScopeGuard(globalThis, () => generation)", app);
        Assert.Contains("scope.enter(r.name === 'project' ? r.key : null)", app);
        Assert.Contains("closeDialog();", app);
    }

    [Fact]
    public void A_slow_insights_answer_shows_the_queue_and_slots_first_and_the_panel_after_the_columns_when_it_comes()
    {
        var r = Run("insights-slow");
        var before = r.GetProperty("before");
        Assert.True(before.GetProperty("queue").GetBoolean());
        Assert.True(before.GetProperty("slots").GetBoolean());
        Assert.Equal(0, before.GetProperty("panels").GetInt32());
        Assert.Equal(1, r.GetProperty("after").GetProperty("panels").GetInt32());
        Assert.True(r.GetProperty("after").GetProperty("directlyAfterCols").GetBoolean());
        Assert.Empty(r.GetProperty("errors").EnumerateArray());
    }

    [Fact]
    public void Leaving_the_page_before_the_insights_arrive_draws_nothing_and_raises_no_error()
    {
        var r = Run("insights-left");
        Assert.Equal(0, r.GetProperty("after").GetProperty("panels").GetInt32());
        Assert.Empty(r.GetProperty("errors").EnumerateArray());
    }

    [Fact]
    public void Failed_insights_leave_the_page_without_the_panel_and_without_an_error()
    {
        var r = Run("insights-fail");
        Assert.True(r.GetProperty("before").GetProperty("queue").GetBoolean());
        Assert.Equal(0, r.GetProperty("after").GetProperty("panels").GetInt32());
        Assert.Empty(r.GetProperty("errors").EnumerateArray());
    }

    [Fact]
    public void The_integration_branch_row_is_plain_text_with_the_merged_tasks_and_the_final_PR_as_a_plain_link()
    {
        var r = Run("header");
        Assert.Equal("DD", r.GetProperty("tag").GetString());
        Assert.StartsWith("integration/alpha1 task merged", r.GetProperty("text").GetString());
        Assert.EndsWith("Final PR (draft) ↗", r.GetProperty("text").GetString());
        Assert.Equal(0, r.GetProperty("code").GetInt32()); // plain text that wraps, not a code box
        Assert.False(r.GetProperty("meta").GetBoolean());
        Assert.Equal("A", r.GetProperty("pr").GetProperty("tag").GetString()); // #858: a plain link to the open PR
        Assert.False(r.GetProperty("raw").GetBoolean());
    }
}
