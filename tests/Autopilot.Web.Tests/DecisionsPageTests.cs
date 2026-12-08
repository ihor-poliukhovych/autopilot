using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Runs the real Knowledge page, with its Decisions group, in Node against a small fake DOM and fake fetch (js/dec-harness.mjs), and checks
/// how the old Decisions tab addresses are redirected. Without Node the harness checks cannot run and each returns.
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
    public void The_Decisions_group_lists_the_same_records_with_their_status_chips_a_New_decision_button_and_a_status_filter_that_folds_with_the_group()
    {
        if (Run("list") is not { } r) return;
        Assert.Equal("Decisions", r.GetProperty("label").GetString());
        Assert.Equal("3", r.GetProperty("groupCount").GetString());
        Assert.Equal(["0001. Store tasks as files", "0002. Secrets stay out of the repo", "0003. Tasks live in a database"], Strings(r.GetProperty("all")));
        Assert.Equal(["superseded by 0003|badge ", "accepted|badge ok", "proposed|badge info"], Strings(r.GetProperty("chips")));
        Assert.Equal(["All", "Accepted", "Proposed", "Superseded", "Other"], Strings(r.GetProperty("chipLabels")));
        Assert.Equal(["docs/adr/0003-database.md"], Strings(r.GetProperty("proposed")));
        Assert.Equal(3, r.GetProperty("cleared").GetArrayLength());
        Assert.False(r.GetProperty("chipsAfterFold").GetBoolean());
        Assert.Equal("bt|New decision", r.GetProperty("newButton").GetString()); // outlined, not blue (#859)
        Assert.True(r.GetProperty("newInGroupRow").GetBoolean());
        Assert.DoesNotContain("No decision open", r.GetProperty("pane").GetString());
    }

    [Fact]
    public void A_project_without_records_still_has_the_group_so_the_first_decision_can_be_made()
    {
        if (Run("empty-group") is not { } r) return;
        Assert.Equal("Decisions", r.GetProperty("group").GetString());
        Assert.Equal("0", r.GetProperty("count").GetString());
        Assert.Equal("New decision", r.GetProperty("newButton").GetString());
    }

    [Fact]
    public void With_a_remote_the_rows_and_the_reader_show_Pending_in_the_pull_request()
    {
        if (Run("pull-request") is not { } r) return;
        Assert.Equal(["Pending in PR #42"], Strings(r.GetProperty("dots")).Where(x => x != "").Distinct().ToArray());
        Assert.Contains("Pending in PR #42", r.GetProperty("meta").GetString());
        Assert.Contains("1 change", r.GetProperty("bar").GetString());
    }

    [Fact]
    public void An_opened_record_shows_its_title_once_rendered_markdown_links_that_open_in_the_reader_and_the_four_actions()
    {
        if (Run("read") is not { } r) return;
        Assert.Equal("0002. Secrets stay out of the repo", r.GetProperty("heading").GetString());
        Assert.Equal(["Edit", "Supersede", "Delete"], Strings(r.GetProperty("buttons")));
        var html = r.GetProperty("html").GetString()!;
        Assert.DoesNotContain("<h1>", html);
        Assert.Contains("href=\"#/p/demo/knowledge/docs%2Fadr%2F0003-database.md\"", html);
        Assert.Contains("href=\"https://example.com\"", html);
        Assert.Contains("Missing sections: Date, Context, Decision, Consequences.", r.GetProperty("missing").GetString());
        Assert.Equal("entry", r.GetProperty("screen").GetString());
        Assert.Equal(["docs/adr/0002-secrets.md"], Strings(r.GetProperty("selectedRows")));
        Assert.Equal("docs/adr/0002-secrets.md", r.GetProperty("path").GetString());
    }

    [Fact]
    public void Picking_a_row_opens_the_record_and_puts_its_path_in_the_address()
    {
        if (Run("read-click") is not { } r) return;
        Assert.Equal("#/p/demo/knowledge/docs%2Fadr%2F0002-secrets.md", r.GetProperty("address").GetString());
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
    public void New_needs_a_title_creates_the_record_through_the_decisions_endpoint_and_opens_it_in_the_editor()
    {
        if (Run("new") is not { } r) return;
        Assert.True(r.GetProperty("form").GetBoolean());
        Assert.Equal("The title must not be empty.", r.GetProperty("emptyError").GetString());
        Assert.Equal(0, r.GetProperty("postsBefore").GetInt32());
        Assert.Equal("Use a queue", r.GetProperty("posts").EnumerateArray().Single().GetProperty("title").GetString());
        Assert.True(r.GetProperty("editor").GetBoolean());
        Assert.Equal("#/p/demo/knowledge/docs%2Fadr%2F0004-queue.md", r.GetProperty("address").GetString());
        Assert.Equal(4, r.GetProperty("rows").GetInt32());
        Assert.Contains("Pending in PR #7", r.GetProperty("toast").GetString());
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
        Assert.Contains("Pending in PR #7", r.GetProperty("toast").GetString());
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
        Assert.Contains("Pending in PR #7", r.GetProperty("toast").GetString());
    }

    [Fact]
    public void The_old_Decisions_addresses_redirect_to_the_Knowledge_page_with_that_record_or_the_group_open()
    {
        if (Run("old-routes") is not { } r) return;
        var routes = r.GetProperty("routes").EnumerateArray().ToArray();
        Assert.Equal("knowledge", routes[0].GetProperty("tab").GetString());
        Assert.Equal("#/p/x/knowledge/docs%2Fadr%2F0007-model-per-role.md", routes[0].GetProperty("redirect").GetString());
        Assert.Equal(["docs/adr/0007-model-per-role.md"], Strings(routes[0].GetProperty("rest")));
        Assert.Equal("#/p/x/knowledge/decisions", routes[1].GetProperty("redirect").GetString());
        Assert.False(routes[2].TryGetProperty("redirect", out _));
        Assert.False(routes[3].TryGetProperty("redirect", out _));

        if (Run("group-route") is not { } g) return;
        Assert.Equal(3, g.GetProperty("rows").GetInt32());
        Assert.True(g.GetProperty("chips").GetBoolean());
    }

    [Fact]
    public void Decisions_is_no_tab_any_more_and_its_page_module_is_gone()
    {
        var routes = File.ReadAllText(Wwwroot("js", "routes.js"));
        var app = File.ReadAllText(Wwwroot("js", "app.js"));
        Assert.DoesNotContain("'decisions',", routes.Split("TAB_IDS = [")[1].Split(']')[0]);
        Assert.DoesNotContain("decisions.js", app);
        Assert.DoesNotContain("['decisions', 'Decisions'", app);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(Wwwroot("js", "routes.js"))!, "decisions.js")));
        Assert.Contains("createDecisionPanel", File.ReadAllText(Wwwroot("js", "knowledge.js")));
    }
}
