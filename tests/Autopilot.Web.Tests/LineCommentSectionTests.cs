using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Task 213, slice 4: the real 'Changed lines' section (linecomments.js) in Node, against a fake DOM and a fake server.
/// Each test runs one scenario of tests/Autopilot.Web.Tests/js/linecomments-harness.mjs. Without Node the tests fail:
/// they must never pass without checking anything.
/// </summary>
public sealed class LineCommentSectionTests
{
    private static JsonElement Run(string scenario)
    {
        var harness = KnowledgePageTests.Find("tests", "Autopilot.Web.Tests", "js", "linecomments-harness.mjs");
        var js = KnowledgePageTests.Find("src", "Autopilot.Web", "wwwroot", "js");
        var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        foreach (var arg in new[] { harness, scenario, js }) info.ArgumentList.Add(arg);
        Process process;
        try { process = Process.Start(info)!; }
        catch (Win32Exception e) { throw new Xunit.Sdk.XunitException("Node is required to run the Changed lines checks and was not found: " + e.Message); }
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
    public void A_row_between_changed_parts_loads_the_unchanged_lines_with_their_old_and_new_numbers()
    {
        var r = Run("unchanged-lines");
        Assert.Equal(["Show 9 unchanged lines", "Show 37 unchanged lines", "Show 8 unchanged lines"], r.GetProperty("before").EnumerateArray().Select(x => x.GetString()));
        var between = r.GetProperty("between");
        Assert.Equal(["11", "13", "text 13"], between[0].EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["47", "49", "text 49"], between[1].EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(37, between[2].GetInt32());
        Assert.Equal(["Show 9 unchanged lines", "Show 8 unchanged lines"], r.GetProperty("afterLoad").EnumerateArray().Select(x => x.GetString()));
        // After a hunk that added a line, old numbers are one behind: new line 53 was old line 50.
        Assert.Equal(["50", "53"], r.GetProperty("tail")[0].EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["path=src%2FX.cs&first=13&last=49"], r.GetProperty("asked").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void A_very_big_change_shows_folders_with_counts_finds_a_file_by_name_and_loads_a_file_only_when_it_is_opened()
    {
        var r = Run("big-change");
        Assert.Equal("This change is very big, so all files are folded. Open the ones you need: each file loads when you open it.", r.GetProperty("note").GetString());
        var folders = r.GetProperty("folders").EnumerateArray().Select(f => string.Join('|', f.EnumerateArray().Select(x => x.GetString()))).ToList();
        Assert.Equal(["|files in the root|1 file|+2 −1", "docs|docs|1 file|+2 −1", "src/Api|src/Api|26 files|+3050 −26"], folders);
        Assert.Equal(0, r.GetProperty("asked0").GetInt32());
        Assert.Equal(9, r.GetProperty("shown").GetInt32());
        Assert.Equal("17 more files", r.GetProperty("moreButton").GetString());
        Assert.Equal(26, r.GetProperty("shownAll").GetInt32());
        Assert.Equal(["src/Api/Controllers/C07.cs"], r.GetProperty("filtered").EnumerateArray().Select(x => x.GetString()));
        // Only the opened file is read, and a binary or too big file says so without a read.
        Assert.Equal(["scope=whole&path=src%2FApi%2FControllers%2FC07.cs&occurrence=0"], r.GetProperty("loaded").GetProperty("calls").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["loaded src/Api/Controllers/C07.cs"], r.GetProperty("loaded").GetProperty("rows").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(1, r.GetProperty("callsAfter").GetInt32());
        var notes = r.GetProperty("notes").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Contains("Binary file, its content is not shown", notes);
        Assert.Contains(notes, n => n!.StartsWith("Too big to show", StringComparison.Ordinal));
        Assert.Equal("No file has that name.", r.GetProperty("none").GetString());
    }

    private static string[] Texts(JsonElement list) => [.. list.EnumerateArray().Select(x => x.GetString()!)];

    // The text of each open editor and whether a person can see it now.
    private static (string, bool)[] Editors(JsonElement list) => [.. list.EnumerateArray().Select(x => (x[0].GetString()!, x[1].GetBoolean()))];

    [Fact]
    public void Unsaved_text_stays_when_its_file_in_a_very_big_change_is_closed_and_opened_again()
    {
        var r = Run("unsaved-reopened-file");
        Assert.Equal([("Not saved yet.", false)], Editors(r.GetProperty("closed")));
        Assert.Equal([("Not saved yet.", true)], Editors(r.GetProperty("reopened")));
        Assert.Equal(1, r.GetProperty("reads").GetInt32());
    }

    [Fact]
    public void Unsaved_text_stays_when_its_folder_is_folded_or_its_file_is_filtered_out_and_another_plus_shows_it_again()
    {
        var r = Run("unsaved-folded-away");
        Assert.Equal([("Not saved yet.", false)], Editors(r.GetProperty("folded")));
        Assert.Equal([("Not saved yet.", true)], Editors(r.GetProperty("afterFolder").GetProperty("texts")));
        Assert.True(r.GetProperty("afterFolder").GetProperty("focus").GetBoolean());
        Assert.Equal([("Not saved yet.", false)], Editors(r.GetProperty("filtered")));
        Assert.Equal([("Not saved yet.", true)], Editors(r.GetProperty("afterFilter").GetProperty("texts")));
        Assert.True(r.GetProperty("afterFilter").GetProperty("focus").GetBoolean());
        Assert.Equal(string.Empty, r.GetProperty("afterFilter").GetProperty("query").GetString());
    }

    [Fact]
    public void Unsaved_text_on_an_unchanged_line_stays_when_more_lines_of_the_same_gap_are_loaded()
    {
        var r = Run("unsaved-in-a-gap");
        Assert.Equal("Show 398 unchanged lines", r.GetProperty("left").GetString());
        Assert.Equal([("Not saved yet.", true)], Editors(r.GetProperty("texts")));
        Assert.Equal(900, r.GetProperty("rows").GetInt32());
        Assert.True(r.GetProperty("inOrder").GetBoolean());
        Assert.False(r.GetProperty("more").GetBoolean());
    }

    [Fact]
    public void In_a_very_big_change_a_comment_is_shown_once_and_folded_rows_say_how_many_comments_they_hold()
    {
        var r = Run("big-comments");
        var before = r.GetProperty("before");
        Assert.Equal(["On a changed line.", "Line is gone."], Texts(before.GetProperty("lost")));
        Assert.Equal("3 comments", before.GetProperty("src").GetString());
        Assert.Equal(string.Empty, before.GetProperty("lib").GetString());
        Assert.Equal("2 comments", before.GetProperty("a").GetString());
        Assert.Equal("1 comment", before.GetProperty("b").GetString());

        // Opened: the comment leaves the list, and its open editor is now under the line with the same text.
        var loaded = r.GetProperty("loaded");
        Assert.Equal(["Line is gone."], Texts(loaded.GetProperty("lost")));
        Assert.Equal(["Edited, not saved."], Texts(loaded.GetProperty("texts")));
        Assert.True(loaded.GetProperty("under").GetBoolean());
        Assert.Equal("1 comment", loaded.GetProperty("a").GetString());

        // Closed again and drawn anew: still once each, one in the file, one in the list, and the new one of an unopened file.
        var after = r.GetProperty("closedAndRedrawn");
        Assert.Equal(["Line is gone.", "New."], Texts(after.GetProperty("lost")));
        Assert.Equal(3, after.GetProperty("drawn").GetInt32());
        Assert.Equal("1 comment", after.GetProperty("a").GetString());
        Assert.Equal("1 comment", after.GetProperty("lib").GetString());
    }

    [Fact]
    public void A_comment_on_an_unchanged_line_leaves_the_list_when_its_line_is_loaded()
    {
        var r = Run("gap-comments");
        Assert.Equal(1, r.GetProperty("before").GetProperty("lost").GetInt32());
        Assert.Equal("1 comment", r.GetProperty("before").GetProperty("head").GetString());
        Assert.Equal(0, r.GetProperty("after").GetProperty("lost").GetInt32());
        Assert.Equal(1, r.GetProperty("after").GetProperty("drawn").GetInt32());
        Assert.Equal("1 comment", r.GetProperty("after").GetProperty("head").GetString());
        Assert.False(r.GetProperty("title").GetBoolean());
    }

    [Fact]
    public void A_moved_branch_says_so_and_reloads_without_losing_unsaved_text_and_the_fallback_offers_no_unchanged_lines()
    {
        var r = Run("branch-moved");
        Assert.Equal("The branch of this run has changed. Reload the change", r.GetProperty("gap").GetProperty("text").GetString());
        Assert.Equal("aaa", r.GetProperty("gap").GetProperty("sent").GetString());
        var kept = r.GetProperty("kept");
        Assert.Equal(["Not saved yet."], Texts(kept.GetProperty("texts")));
        Assert.Contains("Save or cancel your comment first", kept.GetProperty("toast").GetString());
        Assert.True(kept.GetProperty("still").GetBoolean());
        Assert.False(r.GetProperty("reloaded").GetProperty("moved").GetBoolean());
        Assert.Equal(10, r.GetProperty("reloaded").GetProperty("rows").GetInt32());
        Assert.Contains("The branch of this run has changed.", r.GetProperty("file").GetString());
        Assert.Equal(["loaded src/A.cs"], Texts(r.GetProperty("fileAfter")));
        Assert.Equal(1, r.GetProperty("fallback").GetProperty("boxes").GetInt32());
        Assert.False(r.GetProperty("fallback").GetProperty("more").GetBoolean());
    }

    [Fact]
    public void Pressing_another_diff_scope_keeps_unsaved_comment_text_and_switches_when_there_is_none()
    {
        var r = Run("scope-unsaved");
        var kept = r.GetProperty("kept");
        Assert.Equal(["Not saved yet."], kept.GetProperty("texts").EnumerateArray().Select(x => x.GetString()));
        Assert.True(kept.GetProperty("focus").GetBoolean());
        Assert.Equal(["whole"], kept.GetProperty("pressed").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, kept.GetProperty("asked").GetInt32());
        var switched = r.GetProperty("switched");
        Assert.Equal(["implement"], switched.GetProperty("pressed").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(1, switched.GetProperty("asked").GetInt32());
    }

    [Fact]
    public void Without_a_local_branch_the_change_from_diff_lines_offers_no_unchanged_lines()
    {
        var r = Run("no-local-branch");
        Assert.Equal(1, r.GetProperty("boxes").GetInt32());
        Assert.False(r.GetProperty("more").GetBoolean());
    }

    [Fact]
    public void An_editor_that_moves_into_a_file_closed_before_its_lines_arrived_opens_that_file()
    {
        var r = Run("closed-file-editor");
        Assert.Equal([("Edited, not saved.", true)], Editors(r.GetProperty("texts")));
        Assert.Equal("true", r.GetProperty("expanded").GetString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)] // the read of the other scope fails
    public void Comment_text_typed_while_another_diff_scope_loads_stays_with_the_old_change_and_its_pressed_button(int answer)
    {
        var r = Run("scope-typed-while-loading")[answer];
        Assert.Equal([("Typed while loading.", true)], Editors(r.GetProperty("texts")));
        Assert.True(r.GetProperty("focus").GetBoolean());
        Assert.Equal(["whole"], Texts(r.GetProperty("pressed")));
        Assert.Equal("Save or cancel your comment first, then choose the diff scope again.", r.GetProperty("toast").GetString());
    }

    [Fact]
    public void A_diff_scope_that_is_not_opened_for_unsaved_comment_text_says_why()
    {
        Assert.Equal("Save or cancel your comment first, then choose the diff scope again.", Run("scope-refused-toast").GetProperty("toast").GetString());
    }

    [Fact]
    public void A_whole_branch_whose_first_file_is_over_the_size_limit_still_offers_unchanged_lines()
    {
        Assert.Equal("Show 9 unchanged lines", Run("first-file-over-the-limit").GetProperty("more").GetString());
    }

    [Fact]
    public void An_editor_that_moves_into_a_closed_folder_opens_that_folder()
    {
        var r = Run("closed-folder-editor");
        Assert.Equal([("Edited, not saved.", true)], Editors(r.GetProperty("closed").GetProperty("texts")));
        Assert.Equal("true", r.GetProperty("closed").GetProperty("expanded").GetString());
        Assert.Equal([("Edited, not saved.", true)], Editors(r.GetProperty("redrawn")));
    }

    [Fact]
    public void Text_typed_in_the_find_field_stays_when_an_editor_arrives_in_a_file_it_does_not_match()
    {
        var r = Run("editor-arrives-with-typed-find");
        Assert.Equal("b.cs", r.GetProperty("query").GetString());
        Assert.Equal("true", r.GetProperty("expanded").GetString());
        Assert.Equal(["Edited, not saved."], r.GetProperty("texts").EnumerateArray().Select(t => t.GetString()!).ToArray());
    }

    [Fact]
    public void A_file_with_an_editor_that_a_person_folded_stays_folded_after_a_comment_is_deleted()
    {
        var r = Run("folded-file-with-editor");
        Assert.Equal([("Edited, not saved.", true)], Editors(r.GetProperty("before")));
        Assert.Equal([("Edited, not saved.", false)], Editors(r.GetProperty("texts")));
        Assert.Equal("false", r.GetProperty("expanded").GetString());
        Assert.Equal("a.cs", r.GetProperty("query").GetString());
    }

    [Fact]
    public void An_editor_that_moves_to_an_unchanged_line_of_a_folded_file_opens_that_file_once()
    {
        var r = Run("folded-gap-editor");
        Assert.Equal([("Edited, not saved.", true)], Editors(r.GetProperty("moved").GetProperty("texts")));
        Assert.Equal("true", r.GetProperty("moved").GetProperty("expanded").GetString());
        Assert.Equal([("Edited, not saved.", false)], Editors(r.GetProperty("foldedLater")));
        Assert.Equal(20, r.GetProperty("rows").GetInt32());
    }

    [Fact]
    public void In_a_very_big_change_the_find_field_keeps_the_focus_over_a_redraw_and_a_rename_shows_both_paths()
    {
        var r = Run("big-find-and-rename");
        Assert.True(r.GetProperty("focus").GetBoolean());
        Assert.Equal("new", r.GetProperty("value").GetString());
        Assert.Equal("src/Old.cs → src/New.cs", r.GetProperty("rename").GetString());
        Assert.DoesNotContain("null", r.GetProperty("body").GetString());
    }

    [Fact]
    public void The_helpers_name_a_comments_status_and_when_a_rework_can_start()
    {
        var r = Run("helpers");
        Assert.Equal(["local", "ok", "bad", "run"], r.GetProperty("statuses").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(2, r.GetProperty("pending").GetInt32());
        Assert.Equal([false, true, false, false], r.GetProperty("canStart").EnumerateArray().Select(x => x.GetBoolean()));
        Assert.Equal("old", r.GetProperty("anchors")[0].GetProperty("side").GetString());
        Assert.Equal(7, r.GetProperty("anchors")[2].GetProperty("line").GetInt32());
    }

    [Fact]
    public void With_no_comments_the_section_says_so_has_no_rework_button_and_notes_once_that_nothing_is_mirrored()
    {
        var r = Run("empty");
        Assert.Contains("1 files", r.GetProperty("title").GetString());
        Assert.Equal("No comments yet. Hover a line and press +, or Tab to it.", r.GetProperty("empty").GetString());
        Assert.Equal("0 comments ready for rework", r.GetProperty("count").GetString());
        // "Start rework" is on the next-step bar (task 853), not in the section.
        Assert.False(r.GetProperty("reworkButton").GetBoolean());
        Assert.Equal("Comments stay here and are not mirrored to the pull request.", r.GetProperty("localNote").GetString());
        Assert.Contains("Comment on line 2 of src/A.cs", r.GetProperty("plusLabels").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void Saving_a_comment_tells_the_bar_and_confirming_starts_one_rework_and_cancelling_starts_nothing()
    {
        var r = Run("flow");
        Assert.True(r.GetProperty("saveDisabledEmpty").GetBoolean());
        Assert.True(r.GetProperty("saveDisabledBlank").GetBoolean());
        Assert.True(r.GetProperty("saveEnabled").GetBoolean());
        var posted = r.GetProperty("posted");
        Assert.Equal("old", posted.GetProperty("side").GetString());
        Assert.Equal(2, posted.GetProperty("line").GetInt32());
        Assert.True(r.GetProperty("focusOnPlus").GetBoolean());
        Assert.Equal(["Keep the old name."], r.GetProperty("pendingSeen").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("1 comment ready for rework", r.GetProperty("countAfterSave").GetString());
        Assert.Equal(0, r.GetProperty("reworkCallsBeforeConfirm").GetInt32());

        var dialog = r.GetProperty("dialogInfo");
        Assert.True(dialog.GetProperty("open").GetBoolean());
        Assert.Equal("true", dialog.GetProperty("role").GetString());
        Assert.Equal("lc-dialog-title", dialog.GetProperty("labelledBy").GetString());
        Assert.Equal("Start a rework run for #5?", dialog.GetProperty("title").GetString());
        Assert.StartsWith("src/A.cs:2 Keep the old name.", Assert.Single(dialog.GetProperty("items").EnumerateArray()).GetString());
        Assert.True(dialog.GetProperty("focusOnCancel").GetBoolean());

        var escaped = r.GetProperty("afterEscape");
        Assert.False(escaped.GetProperty("open").GetBoolean());
        Assert.Equal(0, escaped.GetProperty("reworkCalls").GetInt32());
        Assert.Equal(1, escaped.GetProperty("commentKept").GetInt32());
        Assert.True(escaped.GetProperty("focusBack").GetBoolean());
        Assert.Equal(JsonValueKind.Null, escaped.GetProperty("result").ValueKind);
        Assert.Equal("j1", r.GetProperty("job").GetProperty("id").GetString());

        Assert.True(r.GetProperty("rework").GetProperty("confirm").GetBoolean());
        Assert.Equal(1, r.GetProperty("rework").GetProperty("commentIds").GetArrayLength());
        Assert.Equal(1, r.GetProperty("reworkCalls").GetInt32());
        Assert.False(r.GetProperty("dialogOpenAfterStart").GetBoolean());
        Assert.Contains("Rework run #j1", r.GetProperty("barAfter").GetString());
        Assert.Equal(0, r.GetProperty("pendingAfter").GetInt32());
        Assert.Contains("In rework #j1", r.GetProperty("lockedBadge").GetString());
        Assert.Equal(0, r.GetProperty("lockedActions").GetInt32());
    }

    [Fact]
    public void A_comment_the_mirror_failed_on_shows_the_reason_and_Send_again_retries_it()
    {
        var r = Run("mirror");
        Assert.Contains("Mirrored to PR !22", r.GetProperty("bar").GetString());
        Assert.False(r.GetProperty("localNote").GetBoolean());
        var bad = r.GetProperty("badText").GetString();
        Assert.Contains("Not sent to PR", bad);
        Assert.Contains("401 from Azure DevOps", bad);
        Assert.Equal(["Send again", "✎", "Delete"], r.GetProperty("badActions").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("On PR !22", r.GetProperty("okText").GetString());
        Assert.EndsWith("/line-comments/c1/mirror", r.GetProperty("mirrorCall").GetProperty("path").GetString());
        Assert.Equal(["ok", "ok"], r.GetProperty("after").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void While_a_run_of_the_task_is_active_nothing_is_pending_for_the_bar_and_the_section_names_the_run()
    {
        var r = Run("busy");
        Assert.False(r.GetProperty("button").GetBoolean());
        Assert.Equal(0, r.GetProperty("pending").GetInt32());
        Assert.Contains("Rework run #j9 · Gate", r.GetProperty("bar").GetString());
    }

    [Fact]
    public void A_comment_in_a_rework_run_is_read_only_and_an_open_one_can_be_edited_and_deleted()
    {
        var locked = Run("locked");
        Assert.Contains("In rework #j3", locked.GetProperty("lockedText").GetString());
        Assert.Equal(0, locked.GetProperty("lockedButtons").GetInt32());
        Assert.Equal(["✎", "Delete"], locked.GetProperty("openButtons").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("1 comment ready for rework", locked.GetProperty("count").GetString());

        var edit = Run("edit-delete");
        Assert.Equal("Use a constant.", edit.GetProperty("startText").GetString());
        Assert.Equal("Use a named constant.", edit.GetProperty("put").GetProperty("text").GetString());
        Assert.Contains("Use a named constant.", edit.GetProperty("edited").GetString());
        Assert.True(edit.GetProperty("deleteCall").GetBoolean());
        Assert.Equal(0, edit.GetProperty("left").GetInt32());
    }

    [Fact]
    public void A_refresh_never_closes_an_open_editor_or_clears_its_text()
    {
        var r = Run("refresh-keeps-editor");
        Assert.True(r.GetProperty("sameEditor").GetBoolean());
        Assert.Equal("half typed", r.GetProperty("text").GetString());
    }

    [Fact]
    public void Without_a_mouse_a_tap_on_a_line_opens_the_comment_unless_text_is_selected()
    {
        var r = Run("tap");
        Assert.Equal(1, r.GetProperty("phone").GetInt32());
        Assert.Equal(0, r.GetProperty("selecting").GetInt32());
        Assert.Equal(0, r.GetProperty("mouse").GetInt32());
        Assert.Equal(0, r.GetProperty("readOnly").GetInt32());
        Assert.Equal(0, r.GetProperty("clearing").GetInt32());
    }

    [Fact]
    public void A_tap_or_plus_on_another_line_keeps_the_open_editor_and_its_unsaved_text()
    {
        var typed = Run("tap").GetProperty("typed");
        Assert.Equal("half typed", typed.GetProperty("afterTap").GetString());
        Assert.Equal("half typed", typed.GetProperty("afterPlus").GetString());
        Assert.Equal(1, typed.GetProperty("editors").GetInt32());
    }

    [Fact]
    public void The_change_view_lists_files_by_folder_folds_boxes_marks_files_and_keeps_comments_under_their_lines()
    {
        var r = Run("change");
        static string[] Strs(JsonElement e) => e.EnumerateArray().Select(x => x.GetString()!).ToArray();

        // Files of tests start folded; the others are open.
        var folded = r.GetProperty("foldedBefore").EnumerateArray().ToDictionary(x => x[0].GetString()!, x => x[1].GetBoolean());
        Assert.True(folded["tests/ATests.cs"]);
        Assert.False(folded["src/A.cs"]);
        Assert.Equal(["src", "lib", "tests"], r.GetProperty("groups").EnumerateArray().Select(g => g[0].GetString()!));
        Assert.Equal(["src/A.cs", "src/B.cs", "src/Old.cs"], Strs(r.GetProperty("groups")[0][1]));
        Assert.Equal("A.cs+1 −1", r.GetProperty("linkText").GetString());

        Assert.Equal(["new"], Strs(r.GetProperty("marksNew")));
        Assert.Equal(["deleted"], Strs(r.GetProperty("marksDeleted")));
        Assert.Equal(["renamed"], Strs(r.GetProperty("marksRenamed")));
        Assert.Equal(["test"], Strs(r.GetProperty("marksTest")));
        Assert.Empty(r.GetProperty("marksPlain").EnumerateArray());
        Assert.Contains("src/Moved.cs → lib/Moved.cs", r.GetProperty("renamedHead").GetString());

        // Each line: old number, new number, sign, text.
        var rows = r.GetProperty("rowsA").EnumerateArray().ToArray();
        Assert.Equal(3, rows.Length);
        Assert.Equal(["1", "1"], Strs(rows[0].GetProperty("nums")));
        Assert.Equal(["2", ""], Strs(rows[1].GetProperty("nums")));
        Assert.Equal(["", "2"], Strs(rows[2].GetProperty("nums")));
        Assert.Equal("−", rows[1].GetProperty("mark").GetString());
        Assert.Equal("+", rows[2].GetProperty("mark").GetString());
        Assert.Contains("del", rows[1].GetProperty("cls").GetString());
        Assert.Contains("add", rows[2].GetProperty("cls").GetString());
        Assert.Equal("TWO", rows[2].GetProperty("code").GetString());

        // A click in the list opens a folded box and focuses it; the head folds a box; a redrawing keeps both choices.
        var go = r.GetProperty("afterGoto");
        Assert.False(go.GetProperty("hidden").GetBoolean());
        Assert.True(go.GetProperty("focus").GetBoolean());
        Assert.Equal("true", go.GetProperty("expanded").GetString());
        Assert.True(r.GetProperty("foldedA").GetBoolean());
        Assert.True(r.GetProperty("afterRedrawFoldedA").GetBoolean());
        Assert.False(r.GetProperty("afterRedrawTestHidden").GetBoolean());

        // The one change has no second 'Changed lines' section; the top bar counts what is not sent and starts the rework.
        Assert.Equal(JsonValueKind.Null, r.GetProperty("title").ValueKind);
        Assert.Contains("comments not sent yet", r.GetProperty("barText").GetString());
        Assert.Equal("Start rework", r.GetProperty("reworkLabel").GetString());
        Assert.False(r.GetProperty("reworkDisabled").GetBoolean());
        Assert.Equal(2, r.GetProperty("commentsUnder").GetInt32());
        Assert.True(r.GetProperty("plus").GetInt32() > 0);
        Assert.True(r.GetProperty("navOpen").GetBoolean());

        // A part that cannot name the line of the branch draws no "+" and no comment, and says why.
        Assert.Equal(0, r.GetProperty("readOnlyPlus").GetInt32());
        Assert.Equal(0, r.GetProperty("readOnlyComments").GetInt32());
        Assert.Contains("Whole branch only", r.GetProperty("readOnlyNote").GetString());
        Assert.True(r.GetProperty("readOnlyRows").GetInt32() > 0);
    }

    [Fact]
    public void The_scope_switch_draws_every_part_as_the_same_change_and_only_the_whole_branch_takes_comments()
    {
        var r = Run("scopes");
        var whole = r.GetProperty("whole");
        Assert.Equal(["src/A.cs"], whole.GetProperty("files").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, whole.GetProperty("raw").GetInt32());
        Assert.False(whole.GetProperty("text").GetBoolean());
        Assert.Equal(1, whole.GetProperty("sections").GetInt32());
        Assert.True(whole.GetProperty("plus").GetInt32() > 0);

        var part = r.GetProperty("implement");
        Assert.Equal(["src/Step.cs"], part.GetProperty("files").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["implement"], part.GetProperty("pressed").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, part.GetProperty("raw").GetInt32());
        Assert.Equal(1, part.GetProperty("sections").GetInt32());
        Assert.Equal(0, part.GetProperty("plus").GetInt32());
        Assert.EndsWith("/runs/7/diff?scope=implement", r.GetProperty("asked").EnumerateArray().Last().GetString());
    }

    [Fact]
    public void A_diff_that_cannot_be_read_shows_the_servers_reason_and_Try_again_instead_of_an_empty_list()
    {
        var r = Run("error");
        Assert.Contains("The branch cannot be read.", r.GetProperty("banner").GetString());
        Assert.True(r.GetProperty("retry").GetBoolean());
        Assert.Equal(0, r.GetProperty("files").GetInt32());
    }

    [Fact]
    public void Two_entries_for_one_path_fold_and_open_on_their_own()
    {
        var r = Run("same-path-twice");
        bool[] Bools(string name) => r.GetProperty(name).EnumerateArray().Select(x => x.GetBoolean()).ToArray();
        Assert.Equal(3, r.GetProperty("links").GetInt32());
        Assert.Equal([true, false, true], Bools("firstFolded"));
        Assert.Equal([false, true, true], Bools("secondFolded"));
        Assert.Equal([false, false, true], Bools("afterGoto"));
        Assert.True(r.GetProperty("focusSecond").GetBoolean());
        Assert.True(r.GetProperty("focusFirst").GetBoolean());
    }

    [Fact]
    public void A_fold_belongs_to_its_file_and_not_to_a_place_in_the_list()
    {
        var r = Run("folds-of-another-list");
        Assert.Equal(["src/A.cs,false", "src/B.cs,true", "src/B.cs,false"], r.GetProperty("first").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["src/B.cs,true", "src/C.cs,false", "src/B.cs,false"], r.GetProperty("second").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void A_file_without_lines_has_its_mark_and_a_note_instead_of_a_blank_box()
    {
        var files = Run("file-notes").EnumerateArray().ToDictionary(x => x[0].GetString()!, x => (Marks: x[1].GetString(), Note: x[2].GetString()));
        Assert.Equal(("", "Binary file, its content is not shown"), files["a.png"]);
        Assert.Equal(("new", "Binary file, its content is not shown"), files["b.png"]);
        Assert.Equal(("deleted", "Binary file, its content is not shown"), files["c.png"]);
        Assert.Equal(("", "Mode 100644 → 100755"), files["run.sh"]);
        Assert.Equal(("renamed", "Renamed, no content change"), files["to.cs"]);
        Assert.Equal(("new", "New empty file"), files["empty.txt"]);
        Assert.Equal(("deleted", "Deleted empty file"), files["gone.txt"]);
        // A mode change is said above the lines too, and an empty file that gets its first line is not new.
        Assert.Equal(("", "Mode 100644 → 100755"), files["both.sh"]);
        Assert.Equal(("", null), files["was-empty.txt"]);
    }

    [Fact]
    public void A_comment_whose_line_is_not_drawn_is_listed_and_keeps_edit_delete_and_Send_again()
    {
        var r = Run("lost-comments");
        Assert.Contains("4 comments not sent yet", r.GetProperty("bar").GetString());
        Assert.Equal(4, r.GetProperty("drawn").GetInt32());
        Assert.Equal("Comments on lines not shown", r.GetProperty("title").GetString());
        var lost = r.GetProperty("lost").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(2, lost.Length);
        Assert.Contains("src/Cut.cs:9", lost[0]);
        Assert.Contains("Send again", lost[0]);
        // The text of a comment is text, never markup.
        Assert.Contains("<b>Not in the diff.</b>", lost[1]);
        Assert.Equal(0, r.GetProperty("markup").GetInt32());
        // A folded box says that it holds a comment.
        Assert.Equal(["1 comment", "1 comment"], r.GetProperty("onHeads").EnumerateArray().Select(x => x.GetString()));

        Assert.True(r.GetProperty("focusFailedSave").GetBoolean());
        Assert.True(r.GetProperty("focusFailedCancel").GetBoolean());
        // A comment that went into an earlier rework run is not listed when its line is gone.
        Assert.False(r.GetProperty("sentBefore")[0].GetBoolean());
        Assert.Equal(1, r.GetProperty("sentBefore")[1].GetInt32());

        Assert.Equal("ok", r.GetProperty("resent").GetString());
        Assert.Contains("Changed.", r.GetProperty("edited").GetString());
        Assert.True(r.GetProperty("focusAfterEdit").GetBoolean());
        Assert.False(r.GetProperty("lostAfter").GetBoolean());
        Assert.Contains("2 comments not sent yet", r.GetProperty("barAfter").GetString());
        Assert.Equal(2, r.GetProperty("left").GetInt32());
    }

    [Fact]
    public void The_change_says_when_comments_stay_local_and_has_no_primary_button_of_its_own()
    {
        var r = Run("change-notes");
        var local = r.GetProperty("local");
        Assert.Contains("Local only", local.GetProperty("bar").GetString());
        Assert.Contains("Start rework", local.GetProperty("bar").GetString());
        Assert.Contains("not mirrored", local.GetProperty("note").GetString());
        Assert.Contains("No comments yet", local.GetProperty("empty").GetString());
        Assert.Equal(0, local.GetProperty("primaries").GetInt32());

        var mirrored = r.GetProperty("mirrored");
        Assert.Contains("Mirrored to PR !22", mirrored.GetProperty("bar").GetString());
        Assert.DoesNotContain("Local only", mirrored.GetProperty("bar").GetString());
        Assert.False(mirrored.GetProperty("note").GetBoolean());
        Assert.False(mirrored.GetProperty("empty").GetBoolean());
        Assert.Equal(0, mirrored.GetProperty("primaries").GetInt32());
    }

    [Fact]
    public void A_redraw_keeps_the_keyboard_focus_and_a_tap_on_a_file_closes_the_list()
    {
        var r = Run("change-focus");
        foreach (var name in new[] { "link", "head", "edit", "rework", "toggle", "outsideKept", "afterCancel" })
        {
            Assert.True(r.GetProperty(name).GetBoolean(), name);
        }

        Assert.Equal("true,true", r.GetProperty("opened").GetString());
        Assert.Equal("false,false", r.GetProperty("picked").GetString());
        Assert.Equal("true,true", r.GetProperty("reopened").GetString());
    }

    [Fact]
    public void A_whole_branch_that_cannot_be_read_by_scope_still_shows_the_change_and_its_comments()
    {
        var r = Run("scope-fails");
        var noBase = r.GetProperty("noBase");
        Assert.Equal(1, noBase.GetProperty("boxes").GetInt32());
        Assert.Equal(1, noBase.GetProperty("comments").GetInt32());
        Assert.Equal(0, noBase.GetProperty("lost").GetInt32());
        Assert.True(noBase.GetProperty("plus").GetInt32() > 0);
        Assert.Contains("has no base commit", noBase.GetProperty("note").GetString());
        Assert.Equal(JsonValueKind.Null, noBase.GetProperty("raw").ValueKind);

        // The second read failed too: the reason, Try again, and the comments in the list.
        var both = r.GetProperty("bothFail");
        Assert.Contains("The branch cannot be read.", both.GetProperty("banner").GetString());
        Assert.True(both.GetProperty("retry").GetBoolean());
        Assert.Equal(1, both.GetProperty("lost").GetInt32());
        Assert.False(both.GetProperty("noChange").GetBoolean());
        var after = r.GetProperty("afterRetry");
        Assert.Equal(1, after.GetProperty("boxes").GetInt32());
        Assert.Equal(0, after.GetProperty("lost").GetInt32());
        Assert.False(after.GetProperty("retry").GetBoolean());

        // A step above the size limit: the note counts the files left out; when not one file fits, the cut text is shown.
        var cut = r.GetProperty("cut");
        Assert.Contains("2 files are left out", cut.GetProperty("note").GetString());
        Assert.Equal(JsonValueKind.Null, cut.GetProperty("raw").ValueKind);
        var nothing = r.GetProperty("nothingFits");
        Assert.Contains("3 files are left out", nothing.GetProperty("note").GetString());
        Assert.Equal("RAW GIT TEXT", nothing.GetProperty("raw").GetString());
        Assert.False(nothing.GetProperty("noChange").GetBoolean());

        // The whole branch above the limit has every file, and every file takes comments; nothing is said to be left out.
        foreach (var name in new[] { "wholeCut", "wholeNothingFits" })
        {
            var whole = r.GetProperty(name);
            Assert.Equal(["src/A.cs", "src/AfterTheCut.cs"], whole.GetProperty("plusFiles").EnumerateArray().Select(x => x.GetString()));
            Assert.Equal(string.Empty, whole.GetProperty("note").GetString());
            Assert.Equal(JsonValueKind.Null, whole.GetProperty("raw").ValueKind);
            Assert.Equal(0, whole.GetProperty("lost").GetInt32());
        }

        var wholeFails = r.GetProperty("wholeCutFails");
        Assert.True(wholeFails.GetProperty("retry").GetBoolean());
        Assert.Equal(1, wholeFails.GetProperty("lost").GetInt32());
        Assert.False(wholeFails.GetProperty("noChange").GetBoolean());

        // A deleted branch has an empty scoped diff; the reason and the comments are shown, not "No changes".
        var gone = r.GetProperty("branchGone");
        Assert.Contains("The branch cannot be read.", gone.GetProperty("banner").GetString());
        Assert.Equal(1, gone.GetProperty("lost").GetInt32());
    }
}
