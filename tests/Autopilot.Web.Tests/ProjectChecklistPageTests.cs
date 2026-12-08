using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Task 321: the checklist block of the project page, run on the real js/projectchecklist.js in Node
/// (tests/Autopilot.Web.Tests/js/checklist-harness.mjs). When Node is not installed each test returns without asserting.
/// </summary>
public sealed class ProjectChecklistPageTests
{
    private static JsonElement? Page(string scenario) => TasksHarness.Run(scenario, "checklist-harness.mjs");

    [Fact]
    public void Open_items_show_Open_and_Skip_and_done_items_show_neither()
    {
        if (Page("open") is not { } r) return;
        Assert.True(r.GetProperty("shown").GetBoolean());
        var rows = r.GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(["conventions", "style-rule", "repo-assets", "doctor"], rows.Select(x => x.GetProperty("id").GetString()));
        Assert.Equal(["To do", "To do", "Done", "Done"], rows.Select(x => x.GetProperty("mark").GetString()));
        Assert.Equal(["Skip"], rows[0].GetProperty("buttons").EnumerateArray().Select(b => b.GetString()));
        Assert.Equal(["#/p/demo/conventions"], rows[0].GetProperty("links").EnumerateArray().Select(b => b.GetString()));
        Assert.Equal(0, rows[2].GetProperty("buttons").GetArrayLength());
        Assert.Contains("2 of 4 still to do", r.GetProperty("text").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("hidden")]
    [InlineData("read-failed")]
    public void Nothing_is_drawn_when_the_list_is_finished_or_cannot_be_read(string scenario)
    {
        if (Page(scenario) is not { } r) return;
        Assert.True(r.GetProperty("block").GetBoolean());
    }

    [Fact]
    public void Skip_sends_the_item_id_and_redraws_with_the_item_skipped()
    {
        if (Page("skip-one") is not { } r) return;
        Assert.Equal("conventions", r.GetProperty("calls")[0][1].GetString());
        Assert.True(r.GetProperty("still").GetBoolean());
        var first = r.GetProperty("rows")[0];
        Assert.Equal("Skipped", first.GetProperty("mark").GetString());
        Assert.Equal(["Bring back"], first.GetProperty("buttons").EnumerateArray().Select(b => b.GetString()));
        Assert.Contains("1 of 4 still to do", r.GetProperty("text").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Skipping_the_last_open_item_removes_the_block()
    {
        if (Page("skip-last") is not { } r) return;
        Assert.Equal("style-rule", r.GetProperty("calls")[0][1].GetString());
        Assert.False(r.GetProperty("attached").GetBoolean());
    }

    [Fact]
    public void Bring_back_sends_the_item_id_and_shows_the_item_open_again()
    {
        if (Page("restore") is not { } r) return;
        Assert.Equal(1, r.GetProperty("restoreButtons").GetInt32());
        Assert.Equal("conventions", r.GetProperty("calls")[0][1].GetString());
        Assert.Equal("To do", r.GetProperty("rows")[0].GetProperty("mark").GetString());
    }

    [Fact]
    public void A_failed_skip_keeps_the_block_as_it_was_and_says_why()
    {
        if (Page("skip-failed") is not { } r) return;
        Assert.True(r.GetProperty("attached").GetBoolean());
        Assert.Equal("To do", r.GetProperty("rows")[0].GetProperty("mark").GetString());
        Assert.Contains("nope", r.GetProperty("toast").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Point_at_a_document_opens_the_form_keeps_it_on_a_refusal_and_posts_the_path()
    {
        if (Page("style-doc") is not { } r) return;
        var before = r.GetProperty("before");
        Assert.Equal(["Point at a document…", "Skip"], before.GetProperty("buttons").EnumerateArray().Select(b => b.GetString()));
        Assert.Equal(0, before.GetProperty("links").GetInt32());
        Assert.False(before.GetProperty("form").GetBoolean());
        var opened = r.GetProperty("opened");
        Assert.True(opened.GetProperty("form").GetBoolean());
        Assert.Equal("true", opened.GetProperty("expanded").GetString());
        Assert.True(opened.GetProperty("focus").GetBoolean());
        var rejected = r.GetProperty("rejected");
        Assert.True(rejected.GetProperty("formKept").GetBoolean());
        Assert.Equal("There is no file nope.md in the repository.", rejected.GetProperty("error").GetString());
        Assert.True(rejected.GetProperty("errorShown").GetBoolean());
        Assert.Equal("true", rejected.GetProperty("invalid").GetString());
        Assert.Equal("nope.md", rejected.GetProperty("value").GetString());
        Assert.Equal(["document", "nope.md"], r.GetProperty("calls")[0].EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("docs/CODE_STYLE.md", r.GetProperty("calls")[1][1].GetString());
        Assert.Equal("Done", r.GetProperty("after").GetProperty("mark").GetString());
        Assert.Equal(0, r.GetProperty("after").GetProperty("buttons").GetArrayLength());
    }
}
