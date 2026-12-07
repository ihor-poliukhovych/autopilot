using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Runs the real Decisions page modules in Node against a small fake DOM and fake fetch (js/dec-harness.mjs), and checks
/// how the page is wired into the app. Without Node the harness checks cannot run and each returns.
/// </summary>
public sealed class DecisionsPageTests
{
    private static JsonElement? Run(string scenario)
    {
        var harness = KnowledgePageTests.Find("tests", "Autopilot.Web.Tests", "js", "dec-harness.mjs");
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

    private static string[] Strings(JsonElement e) => KnowledgePageTests.Strings(e);

    private static string Wwwroot(params string[] relative) => KnowledgePageTests.Find(["src", "Autopilot.Web", "wwwroot", .. relative]);

    [Fact]
    public void The_page_uses_the_knowledge_layout_with_a_420px_list_column_and_lists_number_title_status_chip_and_date()
    {
        if (Run("list") is not { } r) return;
        Assert.Equal("app-layout kb-layout dec-layout", r.GetProperty("layout").GetString());
        Assert.Equal("3 records", r.GetProperty("count").GetString());
        Assert.Equal(["0001 Store tasks as files", "0002 Secrets stay out of the repo", "0003 Tasks live in a database"], Strings(r.GetProperty("all")));
        Assert.Equal(["superseded by 0003|badge ", "accepted|badge ok", "proposed|badge info"], Strings(r.GetProperty("chips")));
        Assert.Contains("2026-11-02", Strings(r.GetProperty("dates"))[1]);
        Assert.Equal(["All statuses", "Accepted", "Proposed", "Superseded", "Other"], Strings(r.GetProperty("statusOptions")));
        Assert.Contains("No decision open", r.GetProperty("pane").GetString());
        Assert.Equal(0, r.GetProperty("paneCircles").GetInt32()); // #859: no "+" circle that looks like a button
        Assert.Equal("bt|New decision", r.GetProperty("newButton").GetString()); // outlined, not blue
        Assert.Equal("kb-head-actions", r.GetProperty("headEnd").GetString());
        Assert.Contains(".dec-layout .kb-head-actions { margin-left: auto; }", File.ReadAllText(Wwwroot("app.css")));
        var css = File.ReadAllText(Wwwroot("app.css"));
        Assert.Contains(".dec-layout { --left-col: 420px;", css);
    }

    [Fact]
    public void Search_and_the_status_filter_narrow_the_list_and_an_empty_result_says_so()
    {
        if (Run("list") is not { } r) return;
        Assert.Equal(["0002-secrets.md"], Strings(r.GetProperty("bySearch")));
        Assert.Equal(["0003-database.md"], Strings(r.GetProperty("byStatus")));
        Assert.Equal("No decision matches the search.", r.GetProperty("none").GetString());
    }

    [Fact]
    public void Without_a_remote_the_page_says_changes_are_not_committed_and_lists_the_changed_files()
    {
        if (Run("list") is not { } r) return;
        Assert.Equal(["modified docs/adr/0002-secrets.md", "new docs/adr/0003-database.md"], Strings(r.GetProperty("changed")));
        var note = r.GetProperty("note").GetString()!;
        Assert.Contains("no remote", note);
        Assert.Contains("stay uncommitted in the project folder", note);
        Assert.Contains("Agent runs read the committed files", note);
    }

    [Fact]
    public void With_a_remote_the_rows_show_Pending_in_the_pull_request_and_the_box_names_the_pull_request()
    {
        if (Run("pull-request") is not { } r) return;
        var chips = Strings(r.GetProperty("chips"));
        Assert.DoesNotContain("Pending", chips[0]);
        Assert.DoesNotContain("Pending", chips[1]);
        Assert.Contains("Pending in PR #42", chips[2]);
        Assert.Contains("Pending in PR #42", r.GetProperty("pendingNote").GetString());
        Assert.Contains("added docs/adr/0003-database.md", r.GetProperty("pendingNote").GetString());
        Assert.Contains("one draft pull request", r.GetProperty("box").GetString());
        Assert.False(r.GetProperty("notCommittedHeading").GetBoolean());
    }

    [Fact]
    public void When_git_cannot_be_read_the_page_says_so_instead_of_showing_an_empty_list()
    {
        if (Run("unknown-changes") is not { } r) return;
        Assert.Contains("cannot be read", r.GetProperty("unknown").GetString());
    }

    [Fact]
    public void A_project_without_records_shows_an_empty_state_with_text_only_and_no_blue_create_button()
    {
        if (Run("empty") is not { } r) return;
        Assert.Contains("0001-title.md in docs/adr", r.GetProperty("list").GetString());
        Assert.Contains("New decision", r.GetProperty("list").GetString());
        Assert.Empty(r.GetProperty("blue").EnumerateArray()); // #859: the only create button is the outlined "+ New decision"
        Assert.Equal(0, r.GetProperty("circles").GetInt32());
        Assert.Equal("bt|New decision", r.GetProperty("newButton").GetString());
        Assert.Equal("0 records", r.GetProperty("count").GetString());
        Assert.True(r.GetProperty("none").GetBoolean());
    }

    [Fact]
    public void An_opened_record_shows_its_title_once_rendered_markdown_links_that_open_in_the_reader_and_the_four_actions()
    {
        if (Run("read") is not { } r) return;
        Assert.Equal("0002. Secrets stay out of the repo", r.GetProperty("heading").GetString());
        Assert.Equal(["Edit", "Supersede", "Delete"], Strings(r.GetProperty("buttons")));
        var html = r.GetProperty("html").GetString()!;
        Assert.DoesNotContain("<h1>", html);
        Assert.Contains("href=\"#/p/demo/decisions/0003-database.md\"", html);
        Assert.Contains("href=\"https://example.com\"", html);
        Assert.Contains("Missing sections: Date, Context, Decision, Consequences.", r.GetProperty("missing").GetString());
        Assert.Equal("entry", r.GetProperty("screen").GetString());
        Assert.Equal(["0002-secrets.md"], Strings(r.GetProperty("selectedRows")));
    }

    [Fact]
    public void Picking_a_row_opens_the_record_and_puts_its_file_in_the_address()
    {
        if (Run("read-click") is not { } r) return;
        Assert.Equal("#/p/demo/decisions/0002-secrets.md", r.GetProperty("address").GetString());
        Assert.StartsWith("0002.", r.GetProperty("heading").GetString());
        Assert.StartsWith("Opened", r.GetProperty("announced").GetString());
    }

    [Fact]
    public void The_editor_checks_the_five_headings_while_typing_saves_with_the_loaded_version_and_goes_back_to_the_reader()
    {
        if (Run("edit") is not { } r) return;
        Assert.Contains("Missing sections", r.GetProperty("first").GetProperty("headings").GetString());
        Assert.Equal("No changes", r.GetProperty("first").GetProperty("unsaved").GetString());
        Assert.StartsWith("All sections are there", r.GetProperty("second").GetProperty("headings").GetString());
        Assert.Equal("Unsaved changes", r.GetProperty("second").GetProperty("unsaved").GetString());
        var put = r.GetProperty("puts").EnumerateArray().Single();
        Assert.Equal("0002-secrets.md", put.GetProperty("file").GetString());
        Assert.Equal("v-0002", put.GetProperty("version").GetString());
        Assert.StartsWith("# 0002. T", put.GetProperty("markdown").GetString());
        Assert.True(r.GetProperty("reader").GetBoolean());
    }

    [Fact]
    public void A_conflicting_save_keeps_the_typed_text_and_tells_the_person_to_reload()
    {
        if (Run("edit-conflict") is not { } r) return;
        Assert.True(r.GetProperty("shown").GetBoolean());
        Assert.Contains("Your text is still here", r.GetProperty("text").GetString());
        Assert.True(r.GetProperty("stillEditing").GetBoolean());
        Assert.Equal("# 0002. Mine\n", r.GetProperty("kept").GetString());
    }

    [Fact]
    public void New_needs_a_title_creates_the_record_and_opens_it_in_the_editor()
    {
        if (Run("new") is not { } r) return;
        Assert.True(r.GetProperty("form").GetBoolean());
        Assert.Equal("The title must not be empty.", r.GetProperty("emptyError").GetString());
        Assert.Equal(0, r.GetProperty("postsBefore").GetInt32());
        Assert.Equal("Use a queue", r.GetProperty("posts").EnumerateArray().Single().GetProperty("title").GetString());
        Assert.True(r.GetProperty("editor").GetBoolean());
        Assert.Equal("#/p/demo/decisions/0004-queue.md", r.GetProperty("address").GetString());
        Assert.Equal(4, r.GetProperty("rows").GetInt32());
    }

    [Fact]
    public void Delete_asks_first_says_records_are_normally_superseded_lists_the_linking_records_and_sends_the_version()
    {
        if (Run("delete") is not { } r) return;
        var asked = r.GetProperty("asked");
        Assert.True(asked.GetProperty("open").GetBoolean());
        Assert.Contains("normally superseded, not deleted", asked.GetProperty("text").GetString());
        Assert.Contains("0003. Tasks live in a database", asked.GetProperty("links").GetString());
        Assert.Equal(0, asked.GetProperty("delsWhileAsking").GetInt32());
        Assert.Equal(0, r.GetProperty("afterCancel").GetInt32());
        Assert.Equal(["/projects/demo/decisions/record?file=0002-secrets.md&version=v-0002"], Strings(r.GetProperty("dels")));
    }

    [Fact]
    public void Supersede_offers_the_other_active_records_with_the_next_number_picked_and_posts_the_pick()
    {
        if (Run("supersede") is not { } r) return;
        Assert.Equal(["0003. Tasks live in a database"], Strings(r.GetProperty("options")));
        Assert.Equal("0003", r.GetProperty("preselected").GetString());
        var post = r.GetProperty("posts").EnumerateArray().Single();
        Assert.Equal("0002-secrets.md", post.GetProperty("file").GetString());
        Assert.Equal("0003", post.GetProperty("by").GetString());
        Assert.Equal("v-0002", post.GetProperty("version").GetString());
    }

    [Fact]
    public void Decisions_is_a_tab_with_its_own_route_and_a_page_module()
    {
        var routes = File.ReadAllText(Wwwroot("js", "routes.js"));
        var app = File.ReadAllText(Wwwroot("js", "app.js"));
        Assert.Contains("'decisions'", routes);
        Assert.Contains("import * as decisions from './decisions.js'", app);
        Assert.Contains("['decisions', 'Decisions', decisions]", app);
    }
}
