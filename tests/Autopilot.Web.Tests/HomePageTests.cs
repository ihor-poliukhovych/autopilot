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
    private static JsonElement? Run(string scenario, string? extra = null)
    {
        var harness = KnowledgePageTests.Find("tests", "Autopilot.Web.Tests", "js", "home-harness.mjs");
        var js = KnowledgePageTests.Find("src", "Autopilot.Web", "wwwroot", "js");
        var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        foreach (var arg in new[] { harness, scenario, js }) info.ArgumentList.Add(arg);
        if (extra is not null) info.ArgumentList.Add(extra);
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

    private static string Field(JsonElement e, string n) => e.GetProperty(n).GetString()!;
    private static string[] Actions(JsonElement e) => e.GetProperty("actions").EnumerateArray().Select(a => a.GetString()!).ToArray();

    [Fact]
    public void A_row_keeps_the_task_title_apart_from_the_project_reason_and_age()
    {
        if (Run("mixed") is not { } r) return;
        var parked = r.GetProperty("rows").EnumerateArray().Last();
        Assert.Equal("Stuck task", Field(parked, "title"));
        Assert.Equal("#12 Stuck task", Field(parked, "task"));
        Assert.Equal("Beta", Field(parked, "project"));
        Assert.Equal("Gate rejected", Field(parked, "reason"));
        Assert.DoesNotContain("Beta", Field(parked, "task"));
        Assert.False(string.IsNullOrEmpty(Field(parked, "age")));
        Assert.DoesNotContain(Field(parked, "age"), Field(parked, "task"));
    }

    [Fact]
    public void The_project_chip_shows_only_when_more_than_one_project_has_items()
    {
        if (Run("reasons") is not { } r) return;
        Assert.Equal(0, r.GetProperty("projectChips").GetInt32());
        Assert.All(r.GetProperty("before").EnumerateArray(), x => Assert.Equal(JsonValueKind.Null, x.GetProperty("project").ValueKind));
    }

    [Fact]
    public void Reason_chips_come_from_the_park_reason_with_a_fallback()
    {
        if (Run("reasons") is not { } r) return;
        var chips = r.GetProperty("before").EnumerateArray().Select(x => Field(x, "reason")).ToArray();
        Assert.Equal(["Gate rejected", "Gate rejected", "Slice failed", "Merge undone", "Triage stale", "Parked"], chips);

        if (Run("mixed") is not { } m) return;
        var kinds = m.GetProperty("rows").EnumerateArray().Select(x => Field(x, "reason")).ToArray();
        Assert.Equal(["Paused", "Needs an answer", "Gate rejected"], kinds);
    }

    [Fact]
    public void The_reason_is_collapsed_then_a_two_line_summary_then_the_full_text_with_code_in_monospace()
    {
        if (Run("reasons") is not { } r) return;
        var before = r.GetProperty("before").EnumerateArray().Last();
        Assert.True(before.GetProperty("detailHidden").GetBoolean());

        var open = r.GetProperty("afterChevron");
        Assert.False(open.GetProperty("detailHidden").GetBoolean());
        Assert.False(open.GetProperty("summaryHidden").GetBoolean());
        Assert.True(open.GetProperty("fullHidden").GetBoolean());
        Assert.Contains("Autopilot.Core/Gate.cs", open.GetProperty("code").EnumerateArray().Select(c => c.GetString()));
        Assert.Contains("README.md", open.GetProperty("code").EnumerateArray().Select(c => c.GetString()));

        var full = r.GetProperty("afterMore");
        Assert.False(full.GetProperty("fullHidden").GetBoolean());
        Assert.True(full.GetProperty("summaryHidden").GetBoolean());
    }

    [Fact]
    public void Mixed_projects_give_one_row_per_item_with_one_right_action_and_a_failed_project_gets_an_error_line()
    {
        if (Run("mixed") is not { } r) return;
        var rows = r.GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(3, rows.Length);
        Assert.Equal(["Alpha", "Alpha", "Beta"], rows.Select(x => Field(x, "project")));
        Assert.Equal(["paused", "question", "parked"], rows.Select(x => Field(x, "kind")));
        Assert.Equal(["resume", "answer", "retry"], rows.Select(x => Field(x, "action")));
        Assert.Equal("#/p/a/inbox", Field(rows[1], "href"));
        Assert.Equal(["resume"], Actions(rows[0]));
        Assert.Equal(["answer"], Actions(rows[1]));
        Assert.Equal(["retry", "open"], Actions(rows[2]));
        Assert.Equal("#/p/b/tasks/12", Field(rows[2], "openHref"));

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
    public void Rows_are_grouped_by_reason_with_a_count_and_oldest_first_and_a_group_collapses()
    {
        if (Run("groups") is not { } r) return;
        var groups = r.GetProperty("initial").EnumerateArray().ToArray();
        Assert.Equal(["Gate rejected, 3", "Slice failed, 1"], groups.Select(g => Field(g, "label")));
        Assert.Equal(["2", "4", "1"], groups[0].GetProperty("ids").EnumerateArray().Select(i => i.GetString()!));
        Assert.False(groups[0].GetProperty("rowsHidden").GetBoolean());

        var after = r.GetProperty("collapsedGroups").EnumerateArray().ToArray();
        Assert.True(after[0].GetProperty("rowsHidden").GetBoolean());
        Assert.False(after[1].GetProperty("rowsHidden").GetBoolean());
    }

    [Fact]
    public void Retry_all_asks_first_declining_makes_no_calls_and_confirming_unparks_each_task_once()
    {
        if (Run("groups") is not { } r) return;
        Assert.Equal(2, r.GetProperty("asked").GetInt32());
        Assert.Empty(r.GetProperty("postsDeclined").EnumerateArray());
        var posts = r.GetProperty("postsConfirmed").EnumerateArray().Select(x => x.GetString()!).Order().ToArray();
        Assert.Equal(["POST /projects/a/pool/parked/1/unpark", "POST /projects/a/pool/parked/2/unpark", "POST /projects/b/pool/parked/4/unpark"], posts);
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
    public void An_empty_workspace_shows_Nothing_needs_you_with_the_time_of_the_last_check_and_a_link_to_the_projects()
    {
        if (Run("empty") is not { } r) return;
        Assert.Equal(0, r.GetProperty("rows").GetInt32());
        Assert.Contains("Nothing needs you", r.GetProperty("text").GetString());
        Assert.Matches(@"^Last checked \d", Field(r, "lastCheck"));
        Assert.True(r.GetProperty("barHidden").GetBoolean());
        Assert.Equal("#/projects", r.GetProperty("link").GetString());
    }

    [Fact]
    public void The_summary_counts_what_needs_you_with_the_group_counts_and_follows_the_project_filter_and_search()
    {
        if (Run("filter") is not { } r) return;
        var initial = r.GetProperty("initial");
        Assert.Equal("5 need you", Field(initial, "summary").Split("Gate")[0]);
        Assert.Equal(["Gate rejected 3", "Slice failed 2"], initial.GetProperty("groups").EnumerateArray().Select(x => x.GetString()!));

        var byProject = r.GetProperty("byProject");
        Assert.StartsWith("2 of 5 need you", Field(byProject, "summary"));
        Assert.Equal(["4", "5"], byProject.GetProperty("ids").EnumerateArray().Select(x => x.GetString()!).Order());
        Assert.Equal(["Gate rejected, 1", "Slice failed, 1"], byProject.GetProperty("labels").EnumerateArray().Select(x => x.GetString()!));

        var bySearch = r.GetProperty("bySearch");
        Assert.Equal(["1", "4"], bySearch.GetProperty("ids").EnumerateArray().Select(x => x.GetString()!).Order());
        Assert.StartsWith("2 of 5 need you", Field(bySearch, "summary"));
        Assert.Equal(["Gate rejected 2"], bySearch.GetProperty("groups").EnumerateArray().Select(x => x.GetString()!));

        var none = r.GetProperty("none");
        Assert.Empty(none.GetProperty("ids").EnumerateArray());
        Assert.StartsWith("0 of 5 need you", Field(none, "summary"));
        Assert.Contains("No tasks match", Field(none, "message"));
    }

    [Fact]
    public void The_project_filter_shows_only_when_several_projects_have_items()
    {
        if (Run("filter") is not { } many) return;
        Assert.False(many.GetProperty("selectHidden").GetBoolean());
        Assert.Equal(["", "a", "b"], many.GetProperty("options").EnumerateArray().Select(x => x.GetString()!));

        if (Run("filter", "single") is not { } one) return;
        Assert.True(one.GetProperty("selectHidden").GetBoolean());
        Assert.StartsWith("3 need you", Field(one.GetProperty("initial"), "summary"));
    }
}
