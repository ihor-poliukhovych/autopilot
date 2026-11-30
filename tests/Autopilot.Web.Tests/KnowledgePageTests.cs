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

    [Fact]
    public void The_tree_groups_entries_by_kind_with_counts_and_keeps_the_proposals_on_the_right()
    {
        if (Run("tree") is not { } r) return;
        Assert.Equal("app-layout kb-layout", r.GetProperty("layout").GetString());
        Assert.Equal("5 entries", r.GetProperty("count").GetString());
        Assert.Equal(["G:Rules", "E:Build steps", "E:Coding style", "G:Glossary", "E:Words we use", "G:Decisions (ADR)", "E:Store tasks as files", "G:Notes", "E:Scratch"],
            Strings(r.GetProperty("rows")));
        Assert.Equal(["2", "1", "1", "1"], Strings(r.GetProperty("groupCounts")));
        Assert.Equal(["code", "style"], Strings(r.GetProperty("tags")));
        Assert.Equal("tree", r.GetProperty("role").GetString());
        Assert.True(r.GetProperty("proposalsShown").GetBoolean());
        Assert.Equal("true", r.GetProperty("proposalsPressed").GetString());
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
    public void Delete_sits_next_to_Edit_only_for_editable_entries_and_asks_with_the_title_path_and_what_links_to_it()
    {
        if (Run("delete") is not { } r) return;
        Assert.False(r.GetProperty("adrHasDelete").GetBoolean(), "a decision record outside docs/knowledge cannot be deleted");
        Assert.True(r.GetProperty("nextToEdit").GetBoolean());
        Assert.Contains("danger", r.GetProperty("deleteClass").GetString());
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
        Assert.Equal("Deleted docs/knowledge/coding-style.md (not committed).", done.GetProperty("toast").GetString());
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
        Assert.Equal(["Status", "Updated", "Context"], Strings(first.GetProperty("facts")));
        Assert.Equal("From tasks #12", first.GetProperty("sources").GetString());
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
        Assert.True(r.GetProperty("adrEditDisabled").GetBoolean(), "decision records outside docs/knowledge are read only");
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
    public void The_knowledge_layout_uses_the_340px_left_column_and_stacks_on_narrow_screens()
    {
        var css = WwwrootFiles.Read("app.css");
        Assert.Contains(".kb-layout { --left-col: 340px;", css);
        Assert.Matches(@"@media \(max-width: 900px\) \{\s*\.kb-layout \{ grid-template-columns: minmax\(0, 1fr\);", css);
    }
}
