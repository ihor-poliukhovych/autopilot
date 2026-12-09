using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>
/// #572, the new look of the Tasks page: the shared filter chips and live indicator, the list beside an open task
/// (1 part list, 2 parts panel, inside the centred width) and the Task tab (facts, body, comments, Edit).
/// The scenarios run the real tasks.js in Node (TasksHarness); without Node they return without asserting.
/// </summary>
public sealed class TasksLookTests
{
    private static string[] Strings(System.Text.Json.JsonElement e) => [.. e.EnumerateArray().Select(x => x.GetString()!)];

    [Fact]
    public void The_filter_row_uses_the_shared_chips_and_filters_the_loaded_list_without_a_request()
    {
        if (TasksHarness.Run("look-filters") is not { } r) return;
        Assert.Equal(["state", "triage", "step", "label", "parent"], Strings(r.GetProperty("chips")));
        // The page opens on the open tasks (STATE Open); the closed one shows when Closed is ticked too.
        Assert.Equal(["10", "1", "2", "3", "4"], Strings(r.GetProperty("all")));
        Assert.Equal(["10", "1", "2", "3", "4", "5"], Strings(r.GetProperty("withClosed")));
        // A filtered tree keeps the group of a matching task, so the task stays in its place.
        Assert.Equal(["10", "1"], Strings(r.GetProperty("needsPerson")));
        Assert.Equal(2, r.GetProperty("set").GetInt32());
        Assert.Equal("1 of 5", r.GetProperty("shown").GetString());
        Assert.Equal(["10", "1", "2", "3", "4"], Strings(r.GetProperty("cleared")));
        Assert.Equal(["4"], Strings(r.GetProperty("p2")));
        Assert.Equal(["1", "2", "3", "4"], Strings(r.GetProperty("flat")));
        Assert.Equal(["4"], Strings(r.GetProperty("searched")));
        Assert.Equal(["10", "2", "4"], Strings(r.GetProperty("statPick")));
        Assert.Equal(r.GetProperty("listsBefore").GetInt32(), r.GetProperty("listsAfter").GetInt32());
    }

    [Fact]
    public void When_every_task_is_closed_the_default_filter_shows_a_card_with_a_button_to_the_closed_tasks()
    {
        if (TasksHarness.Run("all-closed") is not { } r) return;
        var open = r.GetProperty("open");
        var text = open.GetProperty("text").GetString()!;
        Assert.Contains("All tasks are closed", text);
        Assert.Contains("The 2 closed tasks are kept", text);
        Assert.DoesNotContain("No task matches this filter.", text);
        Assert.DoesNotContain("Nothing to show", text);
        Assert.Equal(["Show closed tasks2"], Strings(open.GetProperty("button")));
        var after = r.GetProperty("after");
        Assert.Equal(["1", "2"], Strings(after.GetProperty("rows")));
        Assert.Equal("", after.GetProperty("text").GetString());
        Assert.Equal("2 of 2", after.GetProperty("shown").GetString());
        Assert.Contains("Closed", Strings(after.GetProperty("state")).Single());
        Assert.False(after.GetProperty("clearHidden").GetBoolean());
        Assert.Contains("All tasks are closed", r.GetProperty("cleared").GetString());
        // A filter the person changed keeps the old message.
        Assert.Contains("No task matches this filter.", r.GetProperty("searched").GetString());
        Assert.Equal(r.GetProperty("listsBefore").GetInt32(), r.GetProperty("listsAfter").GetInt32());
    }

    [Fact]
    public void A_project_with_open_tasks_never_shows_the_all_closed_card()
    {
        if (TasksHarness.Run("open-only") is not { } r) return;
        Assert.DoesNotContain("All tasks are closed", r.GetProperty("text").GetString());
        Assert.Equal(["1", "2"], Strings(r.GetProperty("rows")));
    }

    [Fact]
    public void The_head_shows_the_live_indicator_instead_of_a_Refresh_button()
    {
        if (TasksHarness.Run("look-filters") is not { } r) return;
        Assert.Equal(1, r.GetProperty("live").GetInt32());
        Assert.Equal(0, r.GetProperty("refreshButtons").GetInt32());
    }

    [Fact]
    public void The_Task_tab_shows_facts_body_and_comments_and_the_head_pencil_opens_the_form()
    {
        if (TasksHarness.Run("look-tasktab") is not { } r) return;
        Assert.Equal(["State", "Labels", "Parent", "Depends on", "Created"], Strings(r.GetProperty("dts")));
        var dds = Strings(r.GetProperty("dds"));
        Assert.StartsWith("open", dds[0]);
        Assert.Contains("Needs a person", dds[0]);
        Assert.Equal("P1ui", dds[1]); // the depends-on label is shown as Depends on, not as a chip
        Assert.Equal("#10 Feedback loop", dds[2]);
        Assert.Equal("#1 Feedback form", dds[3]);
        Assert.StartsWith("ipoli · 28 Nov", dds[4]);
        Assert.Contains("updated 29 Nov", dds[4]);
        // #854: the panel head has only icon buttons, ✎ by the title and ↗ ✕ in the tab strip; the Task tab has no Edit of its own.
        Assert.Equal(["Edit the task"], Strings(r.GetProperty("buttons")));
        Assert.Equal(["✎"], Strings(r.GetProperty("headText")));
        Assert.Equal(0, r.GetProperty("taskTabEdits").GetInt32());
        Assert.Equal("Split of 178, part 3.", r.GetProperty("body").GetString());
        Assert.Contains("Comments · 1", Strings(r.GetProperty("comments")));
        Assert.Equal(0, r.GetProperty("formBefore").GetInt32());
        Assert.Contains("Save changes", r.GetProperty("formText").GetString());
        Assert.True(r.GetProperty("save").GetProperty("before").GetBoolean());
        Assert.False(r.GetProperty("save").GetProperty("after").GetBoolean());
        Assert.Equal("bt p", r.GetProperty("save").GetProperty("cls").GetString());
        Assert.True(r.GetProperty("comment").GetProperty("before").GetBoolean());
        Assert.False(r.GetProperty("comment").GetProperty("after").GetBoolean());
        Assert.Equal("bt", r.GetProperty("comment").GetProperty("cls").GetString());
    }

    [Fact]
    public void An_open_task_gives_the_list_340px_and_the_panel_the_rest()
    {
        var css = WwwrootFiles.Read("app.css");
        Assert.Matches(@"\.tasks-layout\.has-detail \{[^}]*grid-template-columns: 340px minmax\(0, 1fr\)", css);
        Assert.DoesNotMatch(@"\.tasks-layout\.has-detail \{ --left-col: 520px; \}", css);
        // The narrow list is a one-line tree: the head has no triage, step or label column, and a title wraps to 2 lines (D-068).
        Assert.Matches(@"\.tasks-layout\.has-detail \.tt-c1, \.tasks-layout\.has-detail \.tt-c2, \.tasks-layout\.has-detail \.tt-c3[^{]*\{[^}]*display: none", css);
        Assert.DoesNotContain(".tasks-layout.has-detail .tt-ttl", css);
    }

    [Fact]
    public void Beside_the_panel_a_title_wraps_to_two_lines_and_the_row_grows_with_it()
    {
        var css = WwwrootFiles.Read("app.css");
        var ttl = string.Join(" ", Regex.Matches(css, @"^\.tree-row\.tt-item \.tt-ttl \{[^}]*\}", RegexOptions.Multiline).Select(m => m.Value));
        Assert.Contains("-webkit-line-clamp: 2", ttl);
        Assert.DoesNotContain("nowrap", ttl);
        Assert.Contains("height: auto", Regex.Match(css, @"^\.tree-row\.tt-item, \.plist \.it\.tree-row \{[^}]*\}", RegexOptions.Multiline).Value);
    }

    [Fact]
    public void The_table_reuses_the_shared_header_dots_and_chips_instead_of_its_own()
    {
        var page = WwwrootFiles.Read("js/tasks.js") + WwwrootFiles.Read("js/tasks-table.js");
        Assert.Contains("filterChip(", page);
        Assert.Contains("sortHeader(", page);
        Assert.Contains("stepDots(", page);
        Assert.Contains("liveIndicator(", page);
        Assert.DoesNotMatch(new Regex(@"^\.tt-dot\b", RegexOptions.Multiline), WwwrootFiles.Read("app.css"));
    }
}
