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

    private static List<string?> Strings(JsonElement list) => [.. list.EnumerateArray().Select(e => e.GetString())];

    [Fact]
    public void The_card_detects_once_and_shows_the_values_inline_with_Use_it_and_Review()
    {
        if (Page("detected") is not { } r) return;
        Assert.Equal(1, r.GetProperty("calls").GetArrayLength());
        var detected = Strings(r.GetProperty("detected"));
        Assert.Contains("Detected: {type}: {subject}", detected[0], StringComparison.Ordinal);
        Assert.Contains("41 of 50 commits look like feat(scope)", detected[0], StringComparison.Ordinal);
        Assert.Contains("AGENTS.md", detected[1], StringComparison.Ordinal);
        Assert.Equal(["Use it", "Skip"], Strings(r.GetProperty("rows")[0].GetProperty("buttons")));
        Assert.Equal(["Review…", "Skip"], Strings(r.GetProperty("rows")[2].GetProperty("buttons")));
    }

    [Fact]
    public void Use_it_sends_only_the_conventions_step_and_the_row_turns_done()
    {
        if (Page("use-it") is not { } r) return;
        var body = r.GetProperty("calls")[1][1];
        Assert.True(body.GetProperty("conventions").GetBoolean());
        Assert.False(body.GetProperty("style").GetBoolean());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("repoAssets").ValueKind);
        Assert.True(body.GetProperty("confirm").GetBoolean());
        Assert.Equal("Done", r.GetProperty("rows")[0].GetProperty("mark").GetString());
    }

    [Fact]
    public void A_failed_detection_keeps_the_card_with_Open_and_Skip_and_says_why()
    {
        if (Page("detect-failed") is not { } r) return;
        Assert.Contains("git broke", Strings(r.GetProperty("errors")));
        Assert.Equal(["Skip"], Strings(r.GetProperty("rows")[0].GetProperty("buttons")));
        Assert.Single(Strings(r.GetProperty("rows")[0].GetProperty("links")));
    }

    [Fact]
    public void The_dialog_sends_the_ticked_steps_and_leaves_out_an_unticked_style_step()
    {
        if (Page("dialog-untick") is not { } r) return;
        Assert.Equal([true, true, true], r.GetProperty("before").EnumerateArray().Select(b => b.GetBoolean()));
        Assert.True(r.GetProperty("focused").GetBoolean());
        var text = r.GetProperty("dialogText").GetString()!;
        Assert.Contains("1 agent run, at most 30 steps and 200,000 tokens", text, StringComparison.Ordinal);
        Assert.Contains("What may the agent see?", text, StringComparison.Ordinal);
        Assert.Contains("prompt injection", text, StringComparison.Ordinal);
        var body = r.GetProperty("calls")[1][1];
        Assert.True(body.GetProperty("conventions").GetBoolean());
        Assert.False(body.GetProperty("style").GetBoolean());
        Assert.Equal("rules", body.GetProperty("repoAssets").GetString());
        Assert.True(r.GetProperty("closed").GetBoolean());
    }

    [Fact]
    public void Set_up_is_disabled_while_nothing_is_ticked()
    {
        if (Page("dialog-nothing-ticked") is not { } r) return;
        Assert.True(r.GetProperty("disabled").GetBoolean());
    }

    [Fact]
    public void Esc_and_Cancel_close_the_dialog_without_writing()
    {
        if (Page("dialog-cancel") is not { } r) return;
        Assert.True(r.GetProperty("escClosed").GetBoolean());
        Assert.True(r.GetProperty("focusBack").GetBoolean());
        Assert.True(r.GetProperty("cancelClosed").GetBoolean());
        Assert.Equal(1, r.GetProperty("calls").GetArrayLength()); // only the detection
    }

    [Fact]
    public void The_style_step_is_hidden_when_the_analysis_is_not_available()
    {
        if (Page("not-available") is not { } r) return;
        Assert.False(r.GetProperty("styleStep").GetBoolean());
    }

    [Fact]
    public void While_the_analysis_runs_the_setup_button_is_disabled_and_the_style_row_says_so()
    {
        if (Page("running") is not { } r) return;
        Assert.True(r.GetProperty("disabled").GetBoolean());
        Assert.Equal("The setup is running", r.GetProperty("title").GetString());
        Assert.Contains("The analysis runs in the background.", r.GetProperty("text").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_waiting_proposal_shows_the_line_and_the_link_to_it()
    {
        if (Page("proposal") is not { } r) return;
        Assert.Equal("#/p/demo/knowledge", r.GetProperty("link").GetString());
        Assert.Equal("Open the proposal", r.GetProperty("linkText").GetString());
        Assert.Equal("A Code style proposal waits for your review.", r.GetProperty("waiting").GetString());
    }

    [Fact]
    public void A_failed_skip_keeps_the_block_as_it_was_and_says_why()
    {
        if (Page("skip-failed") is not { } r) return;
        Assert.True(r.GetProperty("attached").GetBoolean());
        Assert.Equal("To do", r.GetProperty("rows")[0].GetProperty("mark").GetString());
        Assert.Contains("nope", r.GetProperty("toast").GetString(), StringComparison.Ordinal);
    }
}
