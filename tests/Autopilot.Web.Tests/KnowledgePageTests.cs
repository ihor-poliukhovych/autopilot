using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Runs the real Knowledge page modules in Node against a small fake DOM and fake fetch
/// (tests/Autopilot.Web.Tests/js/kb-harness.mjs). Without Node the checks cannot run and each test returns.
/// </summary>
public sealed class KnowledgePageTests
{
    internal static string Find(params string[] relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine([dir.FullName, .. relative]);
            if (File.Exists(path) || Directory.Exists(path)) return path;
            dir = dir.Parent;
        }

        throw new FileNotFoundException(Path.Combine(relative));
    }

    internal static JsonElement? Run(string scenario)
    {
        var harness = Find("tests", "Autopilot.Web.Tests", "js", "kb-harness.mjs");
        var js = Find("src", "Autopilot.Web", "wwwroot", "js");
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

    internal static string[] Strings(JsonElement e) => [.. e.EnumerateArray().Select(x => x.GetString() ?? "")];

    [Theory]
    [InlineData("knowledge.js")]
    [InlineData("knowledge-bar.js")]
    [InlineData("knowledge-groups.js")]
    [InlineData("knowledge-entry.js")]
    [InlineData("wizard-restart.js")]
    [InlineData("wizard-summary.js")]
    [InlineData("wizard-account.js")]
    public void The_page_modules_stay_flat_in_the_js_folder_and_within_400_lines(string file)
    {
        var path = Find("src", "Autopilot.Web", "wwwroot", "js", file);
        Assert.True(File.ReadAllLines(path).Length <= 400, file + " has more than 400 lines");
    }

    [Fact]
    public void The_system_group_comes_first_and_a_generated_page_has_a_chip_a_source_link_and_no_edit_or_delete_button()
    {
        if (Run("system") is not { } r) return;
        Assert.Equal(["G:System", "E:Pipeline", "E:Agent roles", "G:Rules"], Strings(r.GetProperty("rows")));
        Assert.Equal("5 entries", r.GetProperty("count").GetString());
        Assert.Equal("generated", r.GetProperty("chip").GetString());
        Assert.Equal("#/p/demo/settings", r.GetProperty("source").GetString());
        Assert.True(r.GetProperty("sourceInBar").GetBoolean(), "a generated page says so in a bar with the source button");
        Assert.Contains("Generated, read only", r.GetProperty("barText").GetString());
        Assert.False(r.GetProperty("edit").GetBoolean());
        Assert.False(r.GetProperty("remove").GetBoolean());
        Assert.True(r.GetProperty("addSkill").GetBoolean());
        Assert.Equal(1, r.GetProperty("starterPosts").GetInt32());
    }

    [Fact]
    public void The_tree_groups_entries_by_kind_with_counts_and_keeps_the_proposals_on_the_right()
    {
        if (Run("tree") is not { } r) return;
        Assert.Equal("app-layout kb-layout", r.GetProperty("layout").GetString());
        Assert.Equal("5 entries", r.GetProperty("count").GetString());
        Assert.Equal(["G:Rules", "E:Build steps", "E:Coding style", "G:Glossary", "E:Words we use", "G:Decisions", "E:Store tasks as files", "G:Notes", "E:Scratch"],
            Strings(r.GetProperty("rows")));
        Assert.Equal(["2", "1", "1", "1"], Strings(r.GetProperty("groupCounts")));
        Assert.Empty(Strings(r.GetProperty("tags")));
        Assert.Equal("tree", r.GetProperty("role").GetString());
        Assert.True(r.GetProperty("proposalsShown").GetBoolean());
        Assert.Equal("true", r.GetProperty("proposalsPressed").GetString());
    }

    [Fact]
    public void The_knowledge_folder_group_shows_empty_files_and_folders_with_marks_a_read_only_reader_and_a_warning_when_missing()
    {
        if (Run("folder") is not { } r) return;
        Assert.Equal("Knowledge folder", Strings(r.GetProperty("order"))[0]);
        Assert.Equal("5 entries", r.GetProperty("count").GetString());
        Assert.Equal("3", r.GetProperty("groupCount").GetString());
        var info = r.GetProperty("info");
        Assert.Equal("D:\\notes", info.GetProperty("path").GetString());
        Assert.Equal("3f9a0c21d7e4", info.GetProperty("hash").GetString());
        Assert.False(info.GetProperty("warning").GetBoolean(), "empty files are no error");
        var rows = r.GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(["area", "The plan", "later", "empty.md", "blank.md"], rows.Select(x => x.GetProperty("title").GetString()));
        Assert.Equal(["later, empty folder", "empty.md, empty", "blank.md, empty"], rows.Where(x => x.GetProperty("empty").GetBoolean()).Select(x => x.GetProperty("label").GetString()));
        Assert.Equal(["No .md files in this folder", "0 bytes: not given to agents", "No text: not given to agents"],
            rows.SelectMany(x => x.GetProperty("tags").EnumerateArray()).Select(t => t.GetProperty("title").GetString()));
        Assert.Equal(JsonValueKind.Null, rows[2].GetProperty("expanded").ValueKind);
        var reader = r.GetProperty("reader");
        Assert.Equal("empty", reader.GetProperty("badge").GetString());
        Assert.Contains("This file is empty", reader.GetProperty("bar").GetString());
        Assert.True(reader.GetProperty("pencil").GetProperty("disabled").GetBoolean());
        Assert.Equal("Edit (not available)", reader.GetProperty("pencil").GetProperty("label").GetString());
        Assert.False(reader.GetProperty("remove").GetBoolean());
        var missing = r.GetProperty("missing");
        Assert.True(missing.GetProperty("drawn").GetBoolean());
        Assert.Equal("0", missing.GetProperty("count").GetString());
        Assert.Equal("alert", missing.GetProperty("role").GetString());
        Assert.Contains("Runs go on without it", missing.GetProperty("warning").GetString());
        Assert.Equal(0, missing.GetProperty("folderRows").GetInt32());
        Assert.False(r.GetProperty("unsetDrawn").GetBoolean(), "without the setting the group is never drawn");
    }

    [Fact]
    public void Changed_this_week_is_the_first_group_with_the_last_seven_days_newest_first_and_the_entries_stay_in_their_kind_group()
    {
        if (Run("recent") is not { } r) return;
        Assert.Equal("G:Changed this week", r.GetProperty("first").GetString());
        // 6 Dec is today: 5 Dec yesterday, 30 Nov is 6 days back (in), 29 Nov is 7 days back (out), a future date and a bad date are out.
        Assert.Equal(["Today one", "Yesterday one", "Edge"], Strings(r.GetProperty("recentTitles")));
        var dates = r.GetProperty("dates").EnumerateArray().ToList();
        Assert.Equal(["today", "yesterday", "Nov 30"], [.. dates.Select(d => d.GetProperty("text").GetString()!)]);
        Assert.Equal(["Updated 2026-12-06", "Updated 2026-12-05", "Updated 2026-11-30"], [.. dates.Select(d => d.GetProperty("title").GetString()!)]);
        Assert.Equal("1", r.GetProperty("groupLevel").GetString());
        Assert.Equal("true", r.GetProperty("expanded").GetString());
        Assert.Equal("3", r.GetProperty("groupCount").GetString());
        Assert.Equal("3 entries", r.GetProperty("groupCountLabel").GetString());
        Assert.Equal([false, false, true], [.. r.GetProperty("recentEnd").EnumerateArray().Select(x => x.GetBoolean())]);
        Assert.Equal(2, r.GetProperty("todayRowsTotal").GetInt32());
        Assert.Equal("8 entries", r.GetProperty("count").GetString());
        Assert.Equal(["2", "0", "6"], Strings(r.GetProperty("kindGroupCounts"))); // the empty Decisions group is always there (task 832)
        var closed = Strings(r.GetProperty("closed"));
        Assert.Equal(["G:Changed this week", "G:Rules"], closed.Take(2));
        Assert.Contains("recent", r.GetProperty("stored").GetString());
        Assert.Equal(["G:Rules", "E:Old", "G:Decisions", "G:Notes", "E:None"], Strings(r.GetProperty("noneRows")));
        Assert.Equal(0, r.GetProperty("noneDates").GetInt32());
        Assert.Equal(["a", "b"], Strings(r.GetProperty("weekHelper")));
        Assert.Equal(["2026-12-01", "(null)"], [.. r.GetProperty("flat").EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Null ? "(null)" : x.GetString()!)]);
    }

    [Fact]
    public void An_entry_with_a_summary_shows_it_on_a_second_line_and_other_rows_are_unchanged()
    {
        if (Run("summary") is not { } r) return;
        Assert.Equal(["Tests fail only under load", "(null)", "<b>bold</b> long text", "(null)"],
            [.. r.GetProperty("flat").EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Null ? "(null)" : x.GetString()!)]);
        var a = r.GetProperty("a");
        Assert.Contains("has-summary", a.GetProperty("cls").GetString());
        Assert.Equal("Tests fail only under load", a.GetProperty("summary").GetString());
        Assert.Equal("Tests fail only under load", a.GetProperty("title").GetString());
        Assert.True(a.GetProperty("textWrapper").GetBoolean());
        Assert.True(a.GetProperty("titleInWrapper").GetBoolean());
        Assert.False(a.GetProperty("titleDirect").GetBoolean());
        Assert.Equal("<b>bold</b> long text", r.GetProperty("markup").GetProperty("summary").GetString());
        foreach (var name in new[] { "blank", "plain" })
        {
            var row = r.GetProperty(name);
            Assert.DoesNotContain("has-summary", row.GetProperty("cls").GetString());
            Assert.Equal(JsonValueKind.Null, row.GetProperty("summary").ValueKind);
            Assert.False(row.GetProperty("textWrapper").GetBoolean());
            Assert.True(row.GetProperty("titleDirect").GetBoolean());
        }

        Assert.StartsWith("docs/knowledge/", r.GetProperty("plain").GetProperty("title").GetString());
        Assert.Equal(0, r.GetProperty("groupSummaries").GetInt32());
        Assert.Equal(1, r.GetProperty("systemRows").GetInt32());
        Assert.Equal(0, r.GetProperty("systemSummaries").GetInt32());
    }

    [Fact]
    public void The_summary_line_css_is_one_muted_line_with_an_ellipsis_scoped_to_the_knowledge_tree()
    {
        var css = File.ReadAllText(Find("src", "Autopilot.Web", "wwwroot", "app.css"));
        var rule = css.Split('\n').Single(l => l.StartsWith(".kb-tree .kb-entry-summary"));
        Assert.Contains("white-space: nowrap", rule);
        Assert.Contains("overflow: hidden", rule);
        Assert.Contains("text-overflow: ellipsis", rule);
        Assert.Contains("color: var(--muted)", rule);
    }

    [Fact]
    public void The_proposals_row_and_the_bar_show_how_many_proposals_wait()
    {
        if (Run("waiting") is not { } r) return;
        var none = r.GetProperty("none");
        Assert.Equal("Proposals to review", none.GetProperty("label").GetString());
        Assert.True(none.GetProperty("countHidden").GetBoolean());
        Assert.True(none.GetProperty("barHidden").GetBoolean());
        Assert.Contains("Nothing waits for you", none.GetProperty("pane").GetString());
        var three = r.GetProperty("three");
        Assert.Equal("3", three.GetProperty("count").GetString());
        Assert.Equal("3 proposals wait for you", three.GetProperty("bar").GetString());
        Assert.False(three.GetProperty("barHidden").GetBoolean());
    }

    [Fact]
    public void The_page_draws_the_list_and_the_counts_from_one_request_and_asks_for_no_proposals_before_the_tree_is_drawn()
    {
        if (Run("one-request") is not { } r) return;
        var loading = r.GetProperty("loading");
        Assert.Equal("Loading the knowledge base…", loading.GetProperty("text").GetString());
        Assert.Equal("muted", loading.GetProperty("cls").GetString());
        Assert.Equal("true", loading.GetProperty("busy").GetString());
        Assert.True(loading.GetProperty("skeletons").GetInt32() > 0);
        Assert.Equal(0, loading.GetProperty("proposalCalls").GetInt32());
        Assert.True(loading.GetProperty("barHidden").GetBoolean());
        Assert.True(loading.GetProperty("countHidden").GetBoolean());
        Assert.Equal(["/projects/demo/kb/tree", "/projects/demo/kb/proposals"], Strings(r.GetProperty("order")));
        Assert.Equal("5 entries", r.GetProperty("drawn").GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, r.GetProperty("drawn").GetProperty("busy").ValueKind);

        var withEntry = r.GetProperty("withEntry");
        Assert.Equal(["/projects/demo/kb/tree", "/projects/demo/kb/entry?path=docs%2Fknowledge%2Fcoding-style.md"], Strings(withEntry.GetProperty("requests")));
        Assert.Equal("3", withEntry.GetProperty("count").GetString());
        Assert.Equal("3 proposals wait for you", withEntry.GetProperty("bar").GetString());
        Assert.True(r.GetProperty("failed").GetProperty("barHidden").GetBoolean());
        Assert.True(r.GetProperty("failed").GetProperty("countHidden").GetBoolean());
        Assert.Equal("0 entries", r.GetProperty("failed").GetProperty("text").GetString());
    }

    [Fact]
    public void The_pending_list_checks_the_pull_request_again_on_request()
    {
        if (Run("pending-check") is not { } r) return;
        var before = r.GetProperty("before");
        Assert.Equal("BUTTON", before.GetProperty("tag").GetString());
        Assert.Equal("button", before.GetProperty("type").GetString());
        Assert.Equal("bt", before.GetProperty("cls").GetString());
        Assert.Equal("Check the pull request again", before.GetProperty("label").GetString());
        Assert.Equal("Read from git at 09:05. Merged or closed pull requests show after a save or a check.", before.GetProperty("line").GetString());
        Assert.True(before.GetProperty("dots").GetInt32() > 0);

        var busy = r.GetProperty("busy");
        Assert.Equal("Checking the pull request…", busy.GetProperty("label").GetString());
        Assert.Equal("true", busy.GetProperty("disabled").GetString());
        Assert.Equal("true", busy.GetProperty("busy").GetString());
        Assert.True(busy.GetProperty("spinner").GetBoolean());
        Assert.True(busy.GetProperty("focus").GetBoolean());
        Assert.Equal(1, busy.GetProperty("calls").GetInt32());
        Assert.False(busy.GetProperty("others").GetBoolean(), "other buttons stay usable");

        var open = r.GetProperty("open");
        Assert.Equal("Checked just now", open.GetProperty("line").GetString());
        Assert.Equal("Check the pull request again", open.GetProperty("label").GetString());
        Assert.Equal(JsonValueKind.Null, open.GetProperty("disabled").ValueKind);
        Assert.True(open.GetProperty("focus").GetBoolean());
        Assert.True(open.GetProperty("shown").GetBoolean());

        var failed = r.GetProperty("failed");
        Assert.Equal("git could not be read.", failed.GetProperty("toast").GetString());
        Assert.True(failed.GetProperty("shown").GetBoolean());
        Assert.False(failed.GetProperty("button").GetBoolean());
        Assert.Equal("Check the pull request again", failed.GetProperty("label").GetString());

        var merged = r.GetProperty("merged");
        Assert.True(merged.GetProperty("button").GetBoolean());
        Assert.True(merged.GetProperty("list").GetBoolean());
        Assert.Equal(0, merged.GetProperty("dots").GetInt32());
        Assert.Equal("PR #175 is merged or closed; nothing is pending", merged.GetProperty("announce").GetString());
        Assert.True(merged.GetProperty("focus").GetBoolean(), "focus moves to the proposals row");

        var phone = r.GetProperty("phone");
        Assert.Equal("Read from git at 09:05.", phone.GetProperty("line").GetString());
        Assert.Contains("flex: 1 1 100%", phone.GetProperty("button").GetString());
        Assert.Contains("min-height: var(--h-touch)", phone.GetProperty("toggle").GetString());
    }

    [Fact]
    public void Every_proposal_opens_on_click_with_Changes_and_Result_and_a_broken_one_shows_its_readable_lines()
    {
        if (Run("proposal-preview") is not { } r) return;
        Assert.Equal(["true", "false", "false", "false", "false"], Strings(r.GetProperty("onLoad")));
        Assert.All(r.GetProperty("opened").EnumerateArray(), o => Assert.Equal("true", o.GetProperty("open").GetString()));
        Assert.Contains("+new item", r.GetProperty("first").GetString());
        var html = r.GetProperty("resultHtml").GetString()!;
        Assert.Contains("<h1>Style</h1>", html);
        Assert.Contains("<li>new item</li>", html);
        Assert.DoesNotContain("title: A", html);
        Assert.False(r.GetProperty("hasPre").GetBoolean());
        Assert.True(r.GetProperty("back").GetBoolean());
        var broken = r.GetProperty("broken3");
        Assert.Contains("does not apply as it is", broken.GetProperty("note").GetString());
        Assert.False(broken.GetProperty("tabs").GetBoolean());
        Assert.True(broken.GetProperty("reject").GetBoolean());
        Assert.False(broken.GetProperty("accept").GetBoolean());
        var opened = r.GetProperty("opened").EnumerateArray().ToArray();
        Assert.Equal("@@ -9,2 +9,3 @@+kept line", opened[1].GetProperty("text").GetString());
        Assert.Equal("+only added", opened[2].GetProperty("text").GetString());
        Assert.Contains("does not apply as it is", r.GetProperty("malformed").GetProperty("note").GetString());
        Assert.True(r.GetProperty("malformed").GetProperty("reject").GetBoolean());
        var fresh = r.GetProperty("fresh");
        Assert.False(fresh.GetProperty("tabs").GetBoolean(), "a new entry has only its Result");
        Assert.Contains("<h1>Fresh</h1>", fresh.GetProperty("html").GetString());
    }

    [Fact]
    public void Each_proposal_is_one_bar_named_by_its_entry_the_first_is_open_and_after_a_decision_the_next_opens()
    {
        if (Run("proposals") is not { } r) return;
        var first = r.GetProperty("first").EnumerateArray().ToArray();
        Assert.Equal("Change “Coding style”", first[0].GetProperty("title").GetString());
        Assert.Equal("New entry “Release checklist”", first[1].GetProperty("title").GetString());
        Assert.Equal("Needs a rewrite: new entry “X”", first[2].GetProperty("title").GetString());
        Assert.Equal(["true", "false", "false"], first.Select(c => c.GetProperty("open").GetString() ?? "").ToArray());
        Assert.Equal(14, first[0].GetProperty("diffLines").GetInt32());
        Assert.Equal(0, first[1].GetProperty("diffLines").GetInt32());
        Assert.Equal("bt p", first[0].GetProperty("acceptClass").GetString());
        Assert.Equal("bt", first[0].GetProperty("rejectClass").GetString());
        Assert.Equal("bt", first[2].GetProperty("rejectClass").GetString()); // closed, so its Reject stays plain (#859)
        Assert.False(first[2].GetProperty("accept").GetBoolean(), "a proposal that needs a rewrite cannot be accepted");
        Assert.Equal("It names files the branch does not have.", first[2].GetProperty("why").GetString());
        Assert.Contains("from #10 #11", first[1].GetProperty("meta").GetString());
        Assert.Contains("+17 −1", first[0].GetProperty("meta").GetString());

        Assert.Equal(20, r.GetProperty("allLines").GetInt32());
        Assert.Equal(["false", "true", "false"], Strings(r.GetProperty("switched")));
        Assert.Equal(["false", "false", "false"], Strings(r.GetProperty("closedAll")));
        var saving = r.GetProperty("saving");
        Assert.Equal("true", saving.GetProperty("busy").GetString());
        Assert.Equal("Saving to the pull request…", saving.GetProperty("status").GetString());
        Assert.True(saving.GetProperty("acceptGone").GetBoolean(), "the item says it is saving in place of its buttons");
        Assert.All(saving.GetProperty("othersDisabled").EnumerateArray(), b => Assert.True(b.GetBoolean(), "no other decision starts while one saves"));
        var after = r.GetProperty("afterAccept");
        Assert.Equal(["New entry “Release checklist”", "Needs a rewrite: new entry “X”"], Strings(after.GetProperty("titles")));
        Assert.Equal(["true", "false"], Strings(after.GetProperty("open")));
        Assert.Equal("2", after.GetProperty("count").GetString());
        Assert.Equal("2 proposals wait for you", after.GetProperty("bar").GetString());
    }

    [Fact]
    public void A_proposal_that_no_longer_fits_its_file_says_why_and_offers_Reject_and_Refresh()
    {
        if (Run("stale") is not { } r) return;
        Assert.Equal("Out of date: change “Coding style”", r.GetProperty("title").GetString());
        Assert.Contains("The file changed after this was written", r.GetProperty("why").GetString());
        Assert.Contains("hunk 1 does not match the file", r.GetProperty("why").GetString());
        Assert.False(r.GetProperty("accept").GetBoolean(), "a proposal that cannot apply has no Accept");
        Assert.True(r.GetProperty("reject").GetBoolean());
        Assert.Equal("bt", r.GetProperty("rejectClass").GetString()); // #859: Refresh is the open proposal's blue step
    }

    [Fact]
    public void Refresh_shows_a_spinner_then_turns_the_item_into_a_normal_change_with_Accept_and_keeps_it_unchanged_on_an_error()
    {
        if (Run("refresh") is not { } r) return;
        var before = r.GetProperty("before");
        Assert.Contains("Refresh rebuilds the change on the current file.", before.GetProperty("why").GetString());
        Assert.Equal(["Reject", "Refresh"], Strings(before.GetProperty("buttons")));
        Assert.Equal("bt p", before.GetProperty("refreshClass").GetString());
        Assert.False(before.GetProperty("accept").GetBoolean());
        var failed = r.GetProperty("failed");
        Assert.Equal("Cannot refresh: No earlier version was found.", failed.GetProperty("toast").GetString());
        Assert.Equal(["Reject", "Refresh"], Strings(failed.GetProperty("buttons")));
        var refreshing = r.GetProperty("refreshing");
        Assert.Equal("Refreshing on the current file", refreshing.GetProperty("status").GetString());
        Assert.Equal("true", refreshing.GetProperty("busy").GetString());
        var after = r.GetProperty("after");
        Assert.Equal("Change “Coding style”", after.GetProperty("title").GetString());
        Assert.Equal(["Reject", "Accept"], Strings(after.GetProperty("buttons")));
        Assert.True(after.GetProperty("rev").GetBoolean());
        Assert.Contains("refreshed", after.GetProperty("meta").GetString());
        Assert.True(after.GetProperty("focusOnAccept").GetBoolean());
        Assert.EndsWith("Refreshed docs/knowledge/coding-style.md. You can accept it now.", after.GetProperty("toast").GetString());
        Assert.Equal(0, after.GetProperty("noAcceptCallYet").GetInt32()); // no proposal changes without a click
    }

    [Theory]
    [InlineData("conflict", "Conflicts with the file: change “Coding style”", "The same lines changed in the file since this was written.", "The diff does not apply")]
    [InlineData("malformed", "Needs a rewrite: change “Coding style”", "Edit and accept shows its added lines next to the file.", "+new line")]
    public void A_conflicting_or_malformed_proposal_offers_Edit_and_accept_with_the_proposed_lines_and_saves_the_edited_text(string scenario, string title, string why, string side)
    {
        if (Run(scenario) is not { } r) return;
        var bar = r.GetProperty("bar");
        Assert.Equal(title, bar.GetProperty("title").GetString());
        Assert.Contains(why, bar.GetProperty("why").GetString());
        Assert.Equal(["Reject", "Edit and accept"], Strings(bar.GetProperty("buttons")));
        Assert.False(bar.GetProperty("refresh").GetBoolean());
        Assert.False(bar.GetProperty("accept").GetBoolean());
        Assert.Equal("bt p", bar.GetProperty("editClass").GetString());
        var opened = r.GetProperty("opened");
        Assert.Equal("Edit and accept", opened.GetProperty("heading").GetString());
        Assert.Equal("No changes", opened.GetProperty("state").GetString());
        Assert.Equal("Text of docs/knowledge/coding-style.md", opened.GetProperty("label").GetString());
        Assert.Equal("current file\n", opened.GetProperty("value").GetString());
        Assert.Contains(scenario == "malformed" ? side : "-a", opened.GetProperty("side").GetString());
        Assert.Equal("0", opened.GetProperty("sideTab").GetString());
        Assert.True(opened.GetProperty("focus").GetBoolean());
        Assert.True(opened.GetProperty("queueHidden").GetBoolean());
        Assert.Equal("Unsaved changes", r.GetProperty("dirty").GetString());
        Assert.Equal("edited file\n", r.GetProperty("body").GetProperty("text").GetString());
        Assert.Equal("v1", r.GetProperty("body").GetProperty("version").GetString());
        Assert.True(r.GetProperty("editorGone").GetBoolean());
        Assert.Contains("Applied docs/knowledge/coding-style.md (edited).", r.GetProperty("toast").GetString());
    }

    [Fact]
    public void Reject_is_offered_and_works_on_out_of_date_rewrite_refreshed_conflict_malformed_and_new_entry_proposals()
    {
        if (Run("reject-all") is not { } r) return;
        Assert.All(r.GetProperty("shown").EnumerateArray(), c => Assert.Contains("Reject", Strings(c.GetProperty("buttons"))));
        Assert.Equal(["1", "2", "3", "4", "5", "6"], Strings(r.GetProperty("rejected")));
        Assert.Equal(6, r.GetProperty("rejectCalls").GetArrayLength());
        Assert.Equal(0, r.GetProperty("left").GetInt32());
    }

    [Fact]
    public void No_create_button_is_blue_New_entry_is_outlined_and_Add_skill_quiet()
    {
        if (Run("stale") is not { } r) return;
        Assert.Equal("bt", r.GetProperty("newClass").GetString());
        Assert.Equal("bt g", r.GetProperty("skillClass").GetString());
    }

    [Fact]
    public void Changes_pending_in_the_pull_request_are_one_line_in_the_bar_a_dot_on_the_row_and_a_bar_on_the_entry()
    {
        if (Run("pending") is not { } r) return;
        Assert.Equal("2 changes pending in PR #175 ▾", r.GetProperty("button").GetString());
        Assert.True(r.GetProperty("listHidden").GetBoolean(), "the file list is closed until asked for");
        Assert.True(r.GetProperty("listShown").GetBoolean());
        Assert.Equal("true", r.GetProperty("expanded").GetString());
        Assert.Equal(["modified docs/knowledge/coding-style.md", "added docs/knowledge/new.md"], Strings(r.GetProperty("files")));
        Assert.Equal("Pending in PR #175", r.GetProperty("dot").GetString());
        Assert.Contains("A change waits: Pending in PR #175", r.GetProperty("bar").GetString());
        Assert.Equal("https://example.com/pr/175", r.GetProperty("barLink").GetString());
    }

    [Fact]
    public void Picking_a_row_selects_it_changes_the_address_in_place_and_a_closed_group_is_remembered()
    {
        if (Run("select") is not { } r) return;
        Assert.Equal(["docs/knowledge/area/build.md"], Strings(r.GetProperty("selected")));
        Assert.Equal(["docs/knowledge/area/build.md"], Strings(r.GetProperty("ariaSelected")));
        Assert.Equal("#/p/demo/knowledge/docs%2Fknowledge%2Farea%2Fbuild.md", r.GetProperty("address").GetString());
        Assert.Equal(8, r.GetProperty("afterCollapse").GetInt32());
        Assert.Equal(8, r.GetProperty("remembered").GetInt32());
        Assert.Equal("#/p/demo/knowledge", r.GetProperty("proposalsAddress").GetString());
        Assert.Equal(0, r.GetProperty("noneSelected").GetInt32());
    }

    [Fact]
    public void The_route_selects_an_entry_and_proposals_or_nothing_means_no_selection()
    {
        if (Run("route") is not { } r) return;
        Assert.Equal(["docs/adr/0001-storage.md"], Strings(r.GetProperty("selected")));
        Assert.Equal("#/p/demo/knowledge/docs%2Fadr%2F0001-storage.md", r.GetProperty("href").GetString());
        var fromRest = r.GetProperty("fromRest").EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Null ? "(none)" : x.GetString() ?? "").ToArray();
        Assert.Equal(["(none)", "(none)", "docs/knowledge/a.md", "docs/knowledge/a.md"], fromRest);
    }

    [Fact]
    public void An_empty_knowledge_folder_says_where_entries_come_from()
    {
        if (Run("empty") is not { } r) return;
        Assert.Equal("0 entries", r.GetProperty("count").GetString());
        Assert.Contains("docs/knowledge", r.GetProperty("empty").GetString());
        Assert.Contains("No entries yet", r.GetProperty("empty").GetString());
    }

    [Fact]
    public void The_analysis_button_shows_the_cost_and_starts_nothing_until_the_confirm()
    {
        if (Run("analysis") is not { } r) return;
        Assert.Equal(0, r.GetProperty("beforeClick").GetProperty("starts").GetInt32());
        Assert.Equal(0, r.GetProperty("beforeClick").GetProperty("estimates").GetInt32());

        var asked = r.GetProperty("asked");
        Assert.True(asked.GetProperty("open").GetBoolean());
        Assert.Contains("up to 1 agent run, 30 steps and 200,000 tokens", asked.GetProperty("text").GetString());
        Assert.Equal(0, asked.GetProperty("startsWhileAsking").GetInt32());

        var cancel = r.GetProperty("afterCancel");
        Assert.Equal(0, cancel.GetProperty("starts").GetInt32());
        Assert.True(cancel.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public void A_confirmed_analysis_calls_start_with_confirm_shows_progress_and_links_to_the_proposals()
    {
        if (Run("analysis") is not { } r) return;
        var bodies = r.GetProperty("startBody").EnumerateArray().ToArray();
        Assert.Single(bodies);
        Assert.True(bodies[0].GetProperty("confirm").GetBoolean());
        Assert.Contains("4 new knowledge base proposals", r.GetProperty("status").GetString());
        Assert.True(r.GetProperty("linked").GetBoolean());
        Assert.True(r.GetProperty("proposalsShown").GetBoolean());
        Assert.Equal("#/p/demo/knowledge", r.GetProperty("address").GetString());
    }

    [Fact]
    public void Delete_sits_next_to_Edit_only_for_editable_entries_and_asks_with_the_title_path_and_what_links_to_it()
    {
        if (Run("delete") is not { } r) return;
        Assert.False(r.GetProperty("adrHasDelete").GetBoolean(), "a decision record outside docs/knowledge cannot be deleted");
        Assert.True(r.GetProperty("nextToEdit").GetBoolean());
        Assert.Equal("bt dz", r.GetProperty("deleteClass").GetString());
        Assert.Contains("No other entry links to it.", r.GetProperty("lonelyText").GetString());

        var asked = r.GetProperty("asked");
        Assert.True(asked.GetProperty("open").GetBoolean());
        Assert.Contains("Coding style", asked.GetProperty("text").GetString());
        Assert.Contains("docs/knowledge/coding-style.md", asked.GetProperty("text").GetString());
        Assert.Contains("2 entries link to it", asked.GetProperty("text").GetString());
        Assert.Equal(["Build steps docs/knowledge/area/build.md", "docs/knowledge/scratch.md"], Strings(asked.GetProperty("links")));
        Assert.Equal("danger", asked.GetProperty("confirmClass").GetString());
    }

    [Fact]
    public void Cancel_sends_nothing_a_failed_delete_keeps_the_entry_and_a_confirmed_one_goes_back_to_the_proposals()
    {
        if (Run("delete") is not { } r) return;
        var cancel = r.GetProperty("afterCancel");
        Assert.Equal(0, cancel.GetProperty("deletes").GetInt32());
        Assert.Equal("docs/knowledge/coding-style.md", cancel.GetProperty("open").GetString());

        var fail = r.GetProperty("afterFail");
        Assert.Equal(["/projects/demo/kb/entry?path=docs%2Fknowledge%2Fcoding-style.md&version=v7"], Strings(fail.GetProperty("deletes")));
        Assert.Equal("docs/knowledge/coding-style.md", fail.GetProperty("open").GetString());
        Assert.Contains("changed since it was loaded", fail.GetProperty("toast").GetString());
        Assert.True(fail.GetProperty("bad").GetBoolean());

        var done = r.GetProperty("afterDelete");
        Assert.Equal(2, done.GetProperty("deletes").GetArrayLength());
        Assert.Equal("Deleted docs/knowledge/coding-style.md. Not committed: this project has no remote, so the files stay as uncommitted changes.", done.GetProperty("toast").GetString());
        Assert.True(done.GetProperty("treeReloaded").GetBoolean());
        Assert.False(done.GetProperty("reader").GetBoolean());
        Assert.True(done.GetProperty("proposals").GetBoolean());
        Assert.Equal("#/p/demo/knowledge", done.GetProperty("address").GetString());
    }

    [Fact]
    public void The_reader_shows_title_kind_tags_facts_markdown_and_links_and_opens_linked_entries_in_place()
    {
        if (Run("reader") is not { } r) return;
        var first = r.GetProperty("first");
        Assert.Equal("Coding style", first.GetProperty("title").GetString());
        Assert.Equal("Rules", first.GetProperty("kind").GetString());
        Assert.Equal(["code", "style"], Strings(first.GetProperty("tags")));
        Assert.Equal(["Status", "Updated", "Context", "Sources"], Strings(first.GetProperty("facts")));
        Assert.Equal("active · updated 2026-11-01 · in the context of every task · from #12", first.GetProperty("factsText").GetString());
        Assert.Equal("from #12", first.GetProperty("sources").GetString());
        Assert.True(first.GetProperty("table").GetBoolean(), "a markdown table renders as a table");
        Assert.True(first.GetProperty("noBar").GetBoolean(), "a plain entry has no next-step bar");
        Assert.Equal(["Build steps"], Strings(first.GetProperty("linksTo")));
        Assert.Contains("None.", first.GetProperty("linkedFromEmpty").GetString());
        Assert.True(first.GetProperty("proposalsGone").GetBoolean());
        Assert.True(first.GetProperty("escaped").GetBoolean(), "HTML in the markdown must stay text");
        Assert.True(first.GetProperty("internalLink").GetBoolean(), "a link to a known entry becomes a page address");
        Assert.True(first.GetProperty("missingStaysText").GetBoolean(), "a link to a missing entry stays as written");

        var second = r.GetProperty("second");
        Assert.Equal("Build steps", second.GetProperty("title").GetString());
        Assert.Equal("#/p/demo/knowledge/docs%2Fknowledge%2Farea%2Fbuild.md", second.GetProperty("address").GetString());
        Assert.Equal(["docs/knowledge/area/build.md"], Strings(second.GetProperty("selected")));

        Assert.Contains("Cannot open this entry", r.GetProperty("missing").GetString());
        Assert.Equal(["docs/knowledge/b.md", "docs/knowledge/b.md", "(none)", "(none)", "(none)", "docs/knowledge/my note.md"], Strings(r.GetProperty("resolve")));
        Assert.Equal("docs/knowledge/a.md", r.GetProperty("address").GetString());
    }

    [Fact]
    public void The_editor_fills_the_fields_marks_unsaved_changes_guards_them_and_saves_with_the_loaded_version()
    {
        if (Run("editor") is not { } r) return;
        var loaded = r.GetProperty("loaded");
        Assert.Equal("Coding style", loaded.GetProperty("title").GetString());
        Assert.Equal("rule", loaded.GetProperty("kind").GetString());
        Assert.Equal("code, style", loaded.GetProperty("tags").GetString());
        Assert.Equal("Old text.", loaded.GetProperty("markdown").GetString());
        Assert.True(loaded.GetProperty("pathReadOnly").GetBoolean());
        Assert.Equal("No changes", loaded.GetProperty("state").GetString());
        Assert.Equal("Unsaved changes", r.GetProperty("dirtyState").GetString());
        Assert.True(r.GetProperty("askedOnLeave").GetBoolean(), "picking another entry with unsaved edits asks first");
        Assert.True(r.GetProperty("keptEditor").GetBoolean(), "Cancel keeps the edits");
        Assert.Contains("changed since it was loaded", r.GetProperty("conflictText").GetString());
        Assert.True(r.GetProperty("conflictKept").GetBoolean());

        var put = r.GetProperty("put");
        Assert.Equal("v1", put.GetProperty("version").GetString());
        Assert.Equal("Coding style rules", put.GetProperty("title").GetString());
        Assert.Equal(["code", "style"], Strings(put.GetProperty("tags")));
        Assert.Equal("New text.", put.GetProperty("markdown").GetString());
        Assert.Equal("Coding style rules", r.GetProperty("afterSave").GetProperty("title").GetString());
    }

    [Fact]
    public void A_new_entry_takes_its_file_name_from_the_title_and_is_created_in_the_knowledge_folder()
    {
        if (Run("editor") is not { } r) return;
        Assert.Equal("New entry", r.GetProperty("newTitle").GetString());
        Assert.Equal("Not saved yet", r.GetProperty("newState").GetString());
        Assert.Equal("docs/knowledge/release-checklist.md", r.GetProperty("slug").GetString());
        Assert.True(r.GetProperty("askedOnDiscard").GetBoolean());
        var post = r.GetProperty("post");
        Assert.Equal("docs/knowledge/release-checklist.md", post.GetProperty("path").GetString());
        Assert.Equal(JsonValueKind.Null, post.GetProperty("version").ValueKind);
        Assert.Equal(["release", "ops"], Strings(post.GetProperty("tags")));
        Assert.Equal("Release checklist", r.GetProperty("afterCreate").GetProperty("reader").GetString());
        Assert.Equal("#/p/demo/knowledge/docs%2Fknowledge%2Frelease-checklist.md", r.GetProperty("afterCreate").GetProperty("address").GetString());
        Assert.True(r.GetProperty("adrEditDisabled").GetBoolean(), "a decision record opens in the Decisions reader, which has its own Edit");
        Assert.Equal(["docs/knowledge/hello-world-2.md", "docs/knowledge/new-entry.md", "true", "false"], Strings(r.GetProperty("slugs")));
    }

    [Fact]
    public void The_search_box_shows_ranked_results_with_marked_snippets_in_place_of_the_tree_and_opens_a_result()
    {
        if (Run("search") is not { } r) return;
        var shown = r.GetProperty("shown");
        Assert.True(shown.GetProperty("treeHidden").GetBoolean());
        Assert.False(shown.GetProperty("resultsHidden").GetBoolean());
        Assert.Equal("2 results for “build”", shown.GetProperty("status").GetString());
        Assert.Equal(["Build steps", "Words we use"], Strings(shown.GetProperty("titles")));
        Assert.Equal(["Rules", "Glossary"], Strings(shown.GetProperty("kinds")));
        Assert.Equal(["Release", "(none)"], Strings(shown.GetProperty("headings")));
        Assert.Equal(["build", "test"], Strings(shown.GetProperty("marks")));
        Assert.Equal("run the build then [link](a.md) test <b>x</b>", shown.GetProperty("snippetText").GetString());
        Assert.Equal(["/projects/demo/kb/search?q=build"], Strings(shown.GetProperty("asked")));

        Assert.Equal("Opened", r.GetProperty("opened").GetProperty("title").GetString());
        Assert.Equal("#/p/demo/knowledge/docs%2Fknowledge%2Farea%2Fbuild.md", r.GetProperty("opened").GetProperty("address").GetString());
        Assert.Equal("Nothing found for “none”.", r.GetProperty("nothing").GetString());
        Assert.Equal("The search failed.", r.GetProperty("failed").GetString());
        var cleared = r.GetProperty("cleared");
        Assert.Equal("", cleared.GetProperty("value").GetString());
        Assert.False(cleared.GetProperty("treeHidden").GetBoolean());
        Assert.True(cleared.GetProperty("resultsHidden").GetBoolean());
        Assert.Equal(["a ", "<MARK>b", " c ", " ", "<MARK>d"], Strings(r.GetProperty("parts")));
        Assert.Equal(["just text"], Strings(r.GetProperty("plain")));
    }

    [Fact]
    public void Groups_follow_the_kind_order_and_unknown_kinds_go_last()
    {
        if (Run("group") is not { } r) return;
        Assert.Equal(["rule", "glossary", "adr", "note", "zeta"], Strings(r.GetProperty("kinds")));
        Assert.Equal(["Build steps", "Coding style"], Strings(r.GetProperty("firstRule")));
    }

    [Fact]
    public void On_a_phone_the_list_comes_first_an_entry_opens_its_own_screen_and_Back_returns_to_the_list()
    {
        if (Run("phone") is not { } r) return;
        Assert.Equal("list", r.GetProperty("first").GetString());
        Assert.True(r.GetProperty("backInRight").GetBoolean());
        Assert.Equal("Back to the list", r.GetProperty("backLabel").GetString());

        var opened = r.GetProperty("opened");
        Assert.Equal("entry", opened.GetProperty("screen").GetString());
        Assert.True(opened.GetProperty("reader").GetBoolean());
        Assert.True(opened.GetProperty("focus").GetBoolean(), "on a phone focus moves to Back when the entry screen opens");
        Assert.Equal("Opened Build steps", opened.GetProperty("announce").GetString());

        var back = r.GetProperty("afterBack");
        Assert.Equal("list", back.GetProperty("screen").GetString());
        Assert.Equal("docs/knowledge/area/build.md", back.GetProperty("focusPath").GetString());
        Assert.True(back.GetProperty("readerKept").GetBoolean(), "Back keeps the open entry");

        Assert.Equal("entry", r.GetProperty("proposals").GetString());
        Assert.Equal("entry", r.GetProperty("newEntry").GetString());
        Assert.Equal("entry", r.GetProperty("routed").GetString());
    }

    [Fact]
    public void Back_after_opening_a_search_hit_returns_focus_to_that_hit_and_falls_back_to_the_search_box()
    {
        if (Run("phone") is not { } r) return;
        var s = r.GetProperty("fromSearch");
        Assert.True(s.GetProperty("treeHiddenInSearch").GetBoolean(), "the tree is hidden while the search has text");
        Assert.Equal("list", s.GetProperty("screen").GetString());
        Assert.True(s.GetProperty("onHit").GetBoolean(), "focus returns to the opened search hit, not a hidden tree row");
        Assert.True(r.GetProperty("fallback").GetBoolean(), "with no hit for the open entry focus goes to the search box");
    }

    [Fact]
    public void The_regions_have_roles_and_labels_the_tree_marks_expanded_and_selected_rows_and_the_open_entry_is_announced()
    {
        if (Run("aria") is not { } r) return;
        var regions = r.GetProperty("regions");
        Assert.Equal(["region", "Knowledge entries"], Strings(regions.GetProperty("left")));
        Assert.Equal(["region", "Entry"], Strings(regions.GetProperty("right")));
        Assert.Equal(["search", "Knowledge search"], Strings(regions.GetProperty("search")));
        Assert.Equal(["region", "Knowledge search results"], Strings(regions.GetProperty("results")));
        Assert.Equal(["tree", "Knowledge entries by kind"], Strings(regions.GetProperty("tree")));
        Assert.Equal(["Entry: Coding style"], Strings(regions.GetProperty("reader")));
        Assert.Equal(["region", "Knowledge proposals"], Strings(regions.GetProperty("proposals")));
        Assert.Equal("Edit entry: Coding style", r.GetProperty("editorLabel").GetString());

        var tree = r.GetProperty("treeAttrs");
        Assert.True(tree.GetProperty("groupsExpanded").GetBoolean());
        Assert.True(tree.GetProperty("groupLevel").GetBoolean());
        Assert.True(tree.GetProperty("entriesSelected").GetBoolean());
        Assert.True(tree.GetProperty("entryLevel").GetBoolean());
        Assert.False(tree.GetProperty("groupHasSelected").GetBoolean(), "group rows expand, they are not selected");
        Assert.Equal(["docs/knowledge/coding-style.md"], Strings(tree.GetProperty("current")));

        var announced = r.GetProperty("announced");
        Assert.Equal("status", announced.GetProperty("role").GetString());
        Assert.Equal("polite", announced.GetProperty("live").GetString());
        Assert.Equal("Opened Coding style", announced.GetProperty("text").GetString());
    }

    [Fact]
    public void The_tab_order_follows_the_visual_order_bar_search_proposals_tree_entry_editor_actions()
    {
        if (Run("aria") is not { } r) return;
        var read = Strings(r.GetProperty("readOrder")).ToList();
        int At(List<string> order, string name) { var i = order.IndexOf(name); Assert.True(i >= 0, $"{name} is not focusable: {string.Join(", ", order)}"); return i; }
        Assert.True(At(read, "kb-analysis-btn") < At(read, "kb-add-skill"));
        Assert.True(At(read, "kb-add-skill") < At(read, "kb-new"));
        Assert.True(At(read, "kb-new") < At(read, "kb-search"));
        Assert.True(At(read, "kb-search") < At(read, "kb-proposals-btn"));
        Assert.True(At(read, "kb-proposals-btn") < At(read, "tree-row"));
        Assert.True(read.LastIndexOf("tree-row") < At(read, "kb-back"));
        Assert.True(At(read, "kb-back") < At(read, "kb-edit"));
        Assert.True(At(read, "kb-edit") < At(read, "kb-delete"));

        var edit = Strings(r.GetProperty("editOrder")).ToList();
        Assert.True(edit.LastIndexOf("tree-row") < At(edit, "kb-back"));
        Assert.True(At(edit, "kb-back") < At(edit, "kb-discard"));
        Assert.True(At(edit, "kb-discard") < At(edit, "kb-save"));
        Assert.True(At(edit, "kb-save") < At(edit, "title"));
        Assert.True(At(edit, "title") < At(edit, "markdown"));
    }

    [Fact]
    public void Knowledge_text_colours_are_only_the_tokens_checked_for_AA_contrast_in_both_themes()
    {
        // PaletteTests checks these tokens at 4.5:1 on --page, --surface and --raised in the light, auto-dark and forced-dark blocks.
        var allowed = new HashSet<string> { "--text", "--muted", "--faint", "--link", "--green", "--amber-text" };
        var css = WwwrootFiles.Read("app.css");
        var start = css.IndexOf("/* Knowledge page:", StringComparison.Ordinal);
        var end = css.IndexOf("/* ----- Inbox", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var kb = css[start..end] + string.Join("\n", css.Split('\n').Where(l => l.StartsWith(".kb-diff", StringComparison.Ordinal) || l.StartsWith(".kb-proposal", StringComparison.Ordinal)));
        var used = System.Text.RegularExpressions.Regex.Matches(kb, @"(?<![\w-])color:\s*var\((--[\w-]+)\)").Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.NotEmpty(used);
        Assert.All(used, t => Assert.True(allowed.Contains(t), $"{t} is used as Knowledge text colour but is not an AA-checked text token"));
    }

    [Fact]
    public void Save_and_delete_outcomes_are_announced_through_the_live_region()
    {
        if (Run("announce") is not { } r) return;
        Assert.Equal("status", r.GetProperty("role").GetString());
        Assert.Equal("polite", r.GetProperty("live").GetString());
        Assert.StartsWith("Save failed:", r.GetProperty("saveFailed").GetString());
        Assert.Equal("Saved docs/knowledge/coding-style.md", r.GetProperty("saved").GetString());
        Assert.StartsWith("Delete failed:", r.GetProperty("deleteFailed").GetString());
        Assert.Equal("Deleted docs/knowledge/coding-style.md", r.GetProperty("deleted").GetString());
    }

    [Fact]
    public void Knowledge_styles_use_only_tokens_and_no_hard_coded_colours()
    {
        var css = WwwrootFiles.Read("app.css");
        var start = css.IndexOf("/* Knowledge page:", StringComparison.Ordinal);
        var end = css.IndexOf("/* Settings page", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var kb = css[start..end] + string.Join("\n", css.Split('\n').Where(l => l.StartsWith(".kb-diff", StringComparison.Ordinal) || l.StartsWith(".kb-proposal", StringComparison.Ordinal)));
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b", kb);
        Assert.DoesNotMatch(@"\b(rgb|rgba|hsl|hsla|oklch)\(", kb);
        Assert.DoesNotMatch(@"(color|background|border-color|outline)\s*:\s*(white|black|red|blue|green|gray|grey)\b", kb);
    }

    [Fact]
    public void The_ask_row_sits_under_the_proposals_row_opens_the_pane_with_its_form_and_hides_while_searching()
    {
        if (Run("ask-row") is not { } r) return;
        var order = r.GetProperty("order").EnumerateArray().Select(x => x.GetInt32()).ToArray();
        Assert.True(order[0] >= 0, "the proposals row is there");
        Assert.Equal([1, 1], [order[1] - order[0], order[2] - order[1]]); // proposals row, then the Ask row, then the tree
        var before = r.GetProperty("before");
        Assert.Equal("false", before.GetProperty("pressed").GetString());
        Assert.Equal("Ask a question", before.GetProperty("label").GetString());
        Assert.Equal("kb-nav", before.GetProperty("cls").GetString());
        Assert.True(before.GetProperty("icon").GetBoolean());
        Assert.Equal(["14", "14", "none", "currentColor", "none", "currentColor"], before.GetProperty("iconShape").EnumerateArray().Select(x => x.GetString()!).ToArray()); // #894: small and outlined
        Assert.False(before.GetProperty("pane").GetBoolean());
        Assert.True(r.GetProperty("proposalsView").GetBoolean(), "the queue is the default right pane");
        var after = r.GetProperty("after");
        Assert.Equal("true", after.GetProperty("pressed").GetString());
        Assert.Equal("false", after.GetProperty("proposalsPressed").GetString());
        Assert.True(after.GetProperty("proposalsGone").GetBoolean());
        var pane = r.GetProperty("pane");
        Assert.Equal("region", pane.GetProperty("role").GetString());
        Assert.Equal(pane.GetProperty("headingId").GetString(), pane.GetProperty("labelled").GetString());
        Assert.Equal("Ask the knowledge base", pane.GetProperty("heading").GetString());
        Assert.False(string.IsNullOrWhiteSpace(pane.GetProperty("sub").GetString()));
        Assert.Equal("Your question", pane.GetProperty("label").GetString());
        Assert.Equal(pane.GetProperty("inputId").GetString(), pane.GetProperty("labelFor").GetString());
        Assert.Equal("500", pane.GetProperty("maxlength").GetString());
        Assert.Equal("For example: why does the gate build on a clean checkout?", pane.GetProperty("placeholder").GetString());
        Assert.Equal("0 / 500", pane.GetProperty("count").GetString());
        Assert.Equal("One Sonnet run, at most 20 steps.", pane.GetProperty("hint").GetString());
        Assert.Equal(1, pane.GetProperty("primary").GetInt32());
        Assert.Equal("Ask", pane.GetProperty("primaryLabel").GetString());
        Assert.True(pane.GetProperty("submitDisabled").GetBoolean(), "Ask is disabled while the box is empty");
        Assert.True(pane.GetProperty("focus").GetBoolean(), "focus goes to the box when the pane opens");
        Assert.Equal("#/p/demo/knowledge/ask", r.GetProperty("address").GetString());
        Assert.True(r.GetProperty("hiddenInSearch").GetProperty("ask").GetBoolean());
        Assert.True(r.GetProperty("hiddenInSearch").GetProperty("proposals").GetBoolean());
        Assert.False(r.GetProperty("shownAgain").GetBoolean());
        var routed = r.GetProperty("routed");
        Assert.True(routed.GetProperty("pane").GetBoolean());
        Assert.Equal("true", routed.GetProperty("pressed").GetString());
        Assert.False(routed.GetProperty("proposals").GetBoolean());
        Assert.Equal("entry", routed.GetProperty("screen").GetString());
        Assert.Equal(["ask", null, null, "docs/knowledge/a.md"], r.GetProperty("fromRest").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void A_question_runs_with_a_status_line_and_Cancel_then_shows_the_answer_with_numbered_sources_that_open_in_the_reader()
    {
        if (Run("ask-answer") is not { } r) return;
        Assert.Equal("48 / 500",r.GetProperty("typed").GetProperty("count").GetString());
        Assert.False(r.GetProperty("typed").GetProperty("disabled").GetBoolean());
        Assert.Equal(0, r.GetProperty("afterEnter").GetInt32());
        var running = r.GetProperty("running");
        Assert.Equal(1, running.GetProperty("calls").GetInt32());
        Assert.Equal("Why does the gate build on a clean checkout?", running.GetProperty("body").GetProperty("question").GetString());
        Assert.True(running.GetProperty("readonly").GetBoolean());
        Assert.True(running.GetProperty("submitDisabled").GetBoolean());
        Assert.Equal("status", running.GetProperty("status").GetString());
        Assert.Equal("polite", running.GetProperty("live").GetString());
        Assert.StartsWith("Reading the knowledge base… ", running.GetProperty("text").GetString());
        Assert.Contains(" s", running.GetProperty("text").GetString());
        Assert.Contains("Cancel", running.GetProperty("text").GetString());
        Assert.True(running.GetProperty("spinner").GetBoolean());
        Assert.Equal("bt", running.GetProperty("cancel").GetString());
        Assert.Equal("true", running.GetProperty("busyAttr").GetString());
        Assert.True(running.GetProperty("treeUsable").GetBoolean(), "the rest of the page stays usable while it runs");
        Assert.Equal(1, r.GetProperty("stillOne").GetInt32());
        Assert.True(r.GetProperty("busyGone").GetBoolean());
        Assert.False(r.GetProperty("readonlyAfter").GetBoolean());
        Assert.Equal("  Why does the gate build on a clean checkout?  ", r.GetProperty("valueKept").GetString());
        var answer = r.GetProperty("answer");
        Assert.Equal("polite", answer.GetProperty("live").GetString());
        Assert.Equal("Answer to Why does the gate build on a clean checkout?", answer.GetProperty("question").GetString());
        var html = answer.GetProperty("html").GetString()!;
        Assert.Contains("clean copy <span class=\"cite\">1</span>", html);
        Assert.Contains("why <span class=\"cite\">2</span>", html);
        Assert.Contains("Not a cite [9]", html);
        Assert.Contains("a[1]", html);
        Assert.DoesNotContain("<b>x</b>", html);
        Assert.Equal("Based on 3 sources", answer.GetProperty("heading").GetString());
        Assert.Equal(["rule", "decision", "note"], Strings(answer.GetProperty("kinds")));
        Assert.Equal(["1 · Build steps", "2 · Store tasks as files", "3 · Later plan"], Strings(answer.GetProperty("titles")));
        Assert.Equal(["#/p/demo/knowledge/docs%2Fknowledge%2Farea%2Fbuild.md", "#/p/demo/knowledge/docs%2Fadr%2F0001-storage.md", "#/p/demo/knowledge/folder%2Fplans%2Flater.md"], Strings(answer.GetProperty("hrefs")));
        Assert.Equal(["docs/knowledge/area/build.md", "docs/adr/0001-storage.md", "folder/plans/later.md"], Strings(answer.GetProperty("paths")));
        Assert.Equal("Answered in 18 s · not saved: it is gone when you leave the page.", answer.GetProperty("foot").GetString());
        Assert.True(answer.GetProperty("focusKept").GetBoolean(), "focus stays in the box");
        var opened = r.GetProperty("opened");
        Assert.Equal("docs/adr/0001-storage.md", opened.GetProperty("reader").GetString());
        Assert.True(opened.GetProperty("askGone").GetBoolean());
        Assert.Equal("false", opened.GetProperty("pressed").GetString());
        var back = r.GetProperty("back");
        Assert.Equal("  Why does the gate build on a clean checkout?  ", back.GetProperty("value").GetString());
        Assert.Equal("Answer to Why does the gate build on a clean checkout?", back.GetProperty("question").GetString());
        Assert.Equal(3, back.GetProperty("sources").GetInt32());
        Assert.Equal(1, back.GetProperty("calls").GetInt32());
        var folderOpened = r.GetProperty("folderOpened");
        Assert.Equal("folder/plans/later.md", folderOpened.GetProperty("reader").GetString());
        Assert.Equal("#/p/demo/knowledge/folder%2Fplans%2Flater.md", folderOpened.GetProperty("address").GetString());
        Assert.Equal("", r.GetProperty("fresh").GetProperty("value").GetString());
        Assert.False(r.GetProperty("fresh").GetProperty("answer").GetBoolean(), "a reload clears the answer");
        Assert.Equal(0, r.GetProperty("stored").GetInt32());
    }

    [Fact]
    public void Cancel_and_Esc_keep_the_question_and_the_no_answer_error_and_retry_states_look_as_drawn()
    {
        if (Run("ask-states") is not { } r) return;
        var cancelled = r.GetProperty("cancelled");
        Assert.False(cancelled.GetProperty("busy").GetBoolean());
        Assert.Equal("How are release notes written?", cancelled.GetProperty("value").GetString());
        Assert.False(cancelled.GetProperty("readonly").GetBoolean());
        Assert.False(cancelled.GetProperty("disabled").GetBoolean());
        Assert.False(cancelled.GetProperty("answer").GetBoolean());
        Assert.False(cancelled.GetProperty("error").GetBoolean());
        Assert.True(cancelled.GetProperty("focus").GetBoolean());
        Assert.False(r.GetProperty("lateAnswer").GetBoolean(), "the answer of a cancelled run is dropped");
        Assert.False(r.GetProperty("escaped").GetProperty("busy").GetBoolean());
        Assert.Equal("How are release notes written?", r.GetProperty("escaped").GetProperty("value").GetString());
        var none = r.GetProperty("none");
        Assert.Equal("kb-nb wait", none.GetProperty("bar").GetString());
        Assert.Contains("The knowledge base has no answer to this", none.GetProperty("text").GetString());
        Assert.Contains("No entry or decision record covers it. If you know the answer, add it as an entry.", none.GetProperty("text").GetString());
        Assert.Equal("bt", none.GetProperty("action").GetString());
        Assert.False(none.GetProperty("answer").GetBoolean());
        Assert.Equal(0, none.GetProperty("sources").GetInt32());
        var error = r.GetProperty("error");
        Assert.Equal("banner bad", error.GetProperty("class").GetString());
        Assert.Equal("alert", error.GetProperty("role").GetString());
        Assert.Equal("The question was not answered: Claude Code is not signed in on this computer.", error.GetProperty("text").GetString());
        Assert.Equal("How are release notes written?", error.GetProperty("value").GetString());
        Assert.True(error.GetProperty("enabled").GetBoolean(), "Ask can be pressed again");
        Assert.False(error.GetProperty("answer").GetBoolean(), "a failed request never shows a half answer");
        Assert.False(error.GetProperty("none").GetBoolean());
        var retried = r.GetProperty("retried");
        Assert.False(retried.GetProperty("error").GetBoolean());
        Assert.True(retried.GetProperty("answer").GetBoolean());
        Assert.True(r.GetProperty("tooLong").GetBoolean(), "a question over 500 characters is not sent");
        Assert.True(r.GetProperty("newEntry").GetProperty("askGone").GetBoolean());
        Assert.True(r.GetProperty("newEntry").GetProperty("editor").GetBoolean());
    }

    [Fact]
    public void On_a_phone_the_ask_row_is_in_the_list_screen_and_opens_the_entry_screen_with_Back()
    {
        if (Run("ask-phone") is not { } r) return;
        Assert.Equal("list", r.GetProperty("first").GetString());
        Assert.True(r.GetProperty("inList").GetBoolean());
        Assert.Equal("entry", r.GetProperty("opened").GetProperty("screen").GetString());
        Assert.True(r.GetProperty("opened").GetProperty("backFocus").GetBoolean());
        Assert.True(r.GetProperty("answered").GetBoolean());
        Assert.Equal("list", r.GetProperty("afterBack").GetProperty("screen").GetString());
        Assert.True(r.GetProperty("afterBack").GetProperty("askKept").GetBoolean(), "Back keeps the Ask pane and its answer");
    }

    [Fact]
    public void The_ask_styles_use_the_mockup_classes_with_44px_touch_targets_wrapping_paths_and_a_visible_focus_ring()
    {
        var css = WwwrootFiles.Read("app.css");
        foreach (var cls in new[] { ".kb-ask-form", ".kb-ask-input", ".kb-ask-busy", ".kb-ask-answer", ".kb-ask-sources", ".kb-ask-src", ".kb-ask-foot", ".cite" })
            Assert.Contains(cls + " {", css);
        Assert.Matches(@"\.kb-ask-input:focus-visible[^{]*\{ outline: 2px solid var\(--blue\);", css);
        Assert.Matches(@"@media \(max-width: 640px\) \{\s*\.kb-ask-row \.bt\.p \{ flex: 1 1 100%; \}", css);
        Assert.Matches(@"\.kb-ask-src a \{[^}]*min-height: var\(--h-touch\)", css);
        Assert.Matches(@"\.kb-ask-busy \.bt, \.kb-ask-row \.bt \{ min-height: var\(--h-touch\); \}", css);
        Assert.Contains("overflow-wrap: anywhere", css[css.IndexOf(".kb-ask-q {", StringComparison.Ordinal)..][..200]);
    }

    [Fact]
    public void The_knowledge_layout_uses_the_340px_left_column_and_stacks_on_narrow_screens()
    {
        var css = WwwrootFiles.Read("app.css");
        Assert.Contains(".kb-layout { --left-col: 340px;", css);
        Assert.Matches(@"@media \(max-width: 900px\) \{\s*\.kb-layout \{ grid-template-columns: minmax\(0, 1fr\);", css);
    }

    [Fact]
    public void The_not_reviewed_rule_uses_the_newer_date_and_day_60_is_fine_and_day_61_is_not()
    {
        if (Run("staledays") is not { } r) return;
        string? Since(string name) => r.GetProperty(name).ValueKind == JsonValueKind.Null ? "(fresh)" : r.GetProperty(name).GetProperty("since").GetString();
        Assert.Equal(60, r.GetProperty("constant").GetInt32());
        Assert.Equal(r.GetProperty("ago90").GetString(), Since("reviewed90"));
        Assert.Equal("(fresh)", Since("reviewed10"));
        Assert.Equal("(fresh)", Since("reviewed60"));
        Assert.Equal(r.GetProperty("ago61").GetString(), Since("reviewed61"));
        Assert.Equal("(fresh)", Since("updatedNewer"));
        Assert.Equal("(fresh)", Since("reviewedNewer"));
        Assert.NotNull(r.GetProperty("onlyUpdatedOld").GetProperty("since").GetString());
        Assert.Null(r.GetProperty("neither").GetProperty("since").GetString());
        Assert.Null(r.GetProperty("missingFields").GetProperty("since").GetString());
        Assert.Null(r.GetProperty("bad").GetProperty("since").GetString());
        Assert.Equal(r.GetProperty("onlyUpdatedOld").GetProperty("since").GetString(), Since("badWithGood"));
        Assert.Null(r.GetProperty("impossible").GetProperty("since").GetString());
        Assert.Equal("2026-10-06", Since("byText"));
        Assert.Equal("(fresh)", Since("byTextEdge"));
    }

    [Fact]
    public void A_not_reviewed_entry_shows_the_amber_dot_and_the_bar_and_mark_reviewed_saves_today_and_clears_both()
    {
        if (Run("notreviewed") is not { } r) return;
        var before = r.GetProperty("before");
        var dots = before.GetProperty("dots");
        var style = dots.GetProperty("docs/knowledge/coding-style.md");
        var old = DateTime.Now.AddDays(-90).ToString("yyyy-MM-dd");
        Assert.Equal($"Not reviewed since {old}", style.GetProperty("title").GetString());
        Assert.Equal($"Not reviewed since {old}", style.GetProperty("label").GetString());
        Assert.Equal("img", style.GetProperty("role").GetString());
        Assert.Equal("kb-sdot", style.GetProperty("cls").GetString());
        Assert.Equal("docs/knowledge/coding-style.md", style.GetProperty("rowTitle").GetString());
        Assert.Equal(JsonValueKind.Null, dots.GetProperty("docs/knowledge/glossary.md").ValueKind);
        Assert.Equal("Not reviewed yet", dots.GetProperty("docs/knowledge/scratch.md").GetProperty("title").GetString());
        Assert.Equal(JsonValueKind.Null, dots.GetProperty("docs/adr/0001-storage.md").ValueKind);
        Assert.Equal(JsonValueKind.Null, dots.GetProperty("system/pipeline").ValueKind);
        Assert.Contains($"Not reviewed since {old}", before.GetProperty("bar").GetString());
        Assert.Equal("Older than 60 days. Read it, fix what is wrong, then mark it reviewed.", before.GetProperty("why").GetString());
        Assert.Contains("kb-nb wait", before.GetProperty("state").GetString());
        Assert.Equal("bt p", before.GetProperty("button").GetString());
        Assert.Equal("Mark reviewed", before.GetProperty("buttonText").GetString());

        // a failed save keeps both and gives the button back
        var failed = r.GetProperty("failed");
        Assert.True(failed.GetProperty("bar").GetBoolean());
        Assert.True(failed.GetProperty("button").GetBoolean());
        Assert.True(failed.GetProperty("busyGone").GetBoolean());
        Assert.True(failed.GetProperty("dot").GetBoolean());
        Assert.True(failed.GetProperty("focused").GetBoolean());
        Assert.Equal("Mark reviewed failed: The entry changed since it was loaded.", failed.GetProperty("announce").GetString());
        Assert.Equal("Mark reviewed failed: The entry changed since it was loaded.", failed.GetProperty("toast").GetProperty("text").GetString());
        Assert.True(failed.GetProperty("toast").GetProperty("bad").GetBoolean());

        // while it saves: busy bar, no button, one PUT more
        var busy = r.GetProperty("busy");
        Assert.Equal("true", busy.GetProperty("aria").GetString());
        Assert.Equal("Saving to the pull request…", busy.GetProperty("status").GetString());
        Assert.Equal("status", busy.GetProperty("role").GetString());
        Assert.True(busy.GetProperty("buttonGone").GetBoolean());
        Assert.Equal(2, busy.GetProperty("puts").GetInt32());

        // the PUT carries today's reviewed date and every other field as it was
        var today = r.GetProperty("after").GetProperty("today").GetString();
        var put = r.GetProperty("put");
        Assert.Equal(today, put.GetProperty("reviewed").GetString());
        Assert.Equal("2026-08-01", put.GetProperty("updated").GetString());
        Assert.Equal("docs/knowledge/coding-style.md", put.GetProperty("path").GetString());
        Assert.Equal("Coding style", put.GetProperty("title").GetString());
        Assert.Equal("rule", put.GetProperty("kind").GetString());
        Assert.Equal(["code", "style"], Strings(put.GetProperty("tags")));
        Assert.Equal("active", put.GetProperty("status").GetString());
        Assert.Equal(["12"], Strings(put.GetProperty("sources")));
        Assert.True(put.GetProperty("always").GetBoolean());
        Assert.Equal(["implementer"], Strings(put.GetProperty("roles")));
        Assert.Equal("Keep it short.", put.GetProperty("markdown").GetString());
        Assert.Equal("v1", put.GetProperty("version").GetString());

        var after = r.GetProperty("after");
        Assert.False(after.GetProperty("bar").GetBoolean());
        Assert.Equal(JsonValueKind.Null, after.GetProperty("dots").GetProperty("docs/knowledge/coding-style.md").ValueKind);
        Assert.Contains($"reviewed {today}", after.GetProperty("facts").GetString());
        Assert.Equal("Saved docs/knowledge/coding-style.md.", after.GetProperty("toast").GetProperty("text").GetString()![..37]);

        // decision records get neither; an entry with no dates has its own wording; a fresh one has no bar
        Assert.False(r.GetProperty("adr").GetProperty("bar").GetBoolean());
        Assert.Equal(JsonValueKind.Null, r.GetProperty("adr").GetProperty("dot").ValueKind);
        Assert.Contains("Not reviewed yet", r.GetProperty("none").GetProperty("bar").GetString());
        Assert.StartsWith("This entry has no reviewed or updated date.", r.GetProperty("none").GetProperty("why").GetString());
        Assert.False(r.GetProperty("fresh").GetProperty("bar").GetBoolean());
    }

    [Fact]
    public void The_amber_dot_is_a_seven_pixel_circle_filled_with_the_amber_token()
    {
        var css = WwwrootFiles.Read("app.css");
        Assert.Matches(@"\.kb-sdot \{[^}]*width: 7px; height: 7px;[^}]*background: var\(--amber\);", css);
    }
}
