using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// #648: the Pool page is one dashboard card, the Running now and Queue rows are narrow, and the queue is ordered by drag and drop
/// or the keyboard. Each test runs one scenario of js/pool-queue-harness.mjs in Node: the real pool.js with a fake DOM and a fake
/// server that records the move calls. Without Node the tests fail.
/// </summary>
public sealed class PoolDashboardTests
{
    private static JsonElement Run(string scenario)
    {
        var harness = KnowledgePageTests.Find("tests", "Autopilot.Web.Tests", "js", "pool-queue-harness.mjs");
        var js = KnowledgePageTests.Find("src", "Autopilot.Web", "wwwroot", "js");
        var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        foreach (var arg in new[] { harness, scenario, js }) info.ArgumentList.Add(arg);
        Process process;
        try { process = Process.Start(info)!; }
        catch (Win32Exception e) { throw new Xunit.Sdk.XunitException("Node is required to run the Pool queue checks and was not found: " + e.Message); }
        using (process)
        {
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, error.Result);
            return JsonDocument.Parse(output).RootElement.Clone();
        }
    }

    private static string[] Strings(JsonElement list) => list.EnumerateArray().Select(e => e.GetString()!).ToArray();

    private static (string Id, int Position)[] Moves(JsonElement r) =>
        r.GetProperty("posts").EnumerateArray().Select(p => (p.GetProperty("id").GetString()!, p.GetProperty("position").GetInt32())).ToArray();

    // ----- #858: the state line next to the chip, with one step; one Resume for every pause -----

    [Theory]
    [InlineData("resumeSub", "infrastructure", "a tool or the network failed", "Resume (blue)")]
    [InlineData("resumeSubBudget", "infrastructure", "the usage limit was reached", "Resume (blue)")]
    [InlineData("resumeRecord", "infrastructure", "a tool failed", "Resume (blue)")]
    [InlineData("resumeSubUsage", "usage-limit", "usage limit", "Resume now (blue)")]
    [InlineData("pauseNow", "paused", "Paused by you at", "Resume (blue)")]
    [InlineData("pausing", "pausing", "1 task finishes, no new ones start", "Resume (blue)")]
    public void Every_pause_shows_one_sentence_and_one_Resume_that_posts_to_resume(string scenario, string state, string words, string step)
    {
        var r = Run(scenario);
        Assert.Equal(state, r.GetProperty("state").GetString());
        Assert.Contains(words, r.GetProperty("say").GetString(), StringComparison.Ordinal);
        Assert.Equal([step], Strings(r.GetProperty("actions")));
        Assert.Equal(1, r.GetProperty("resumes").GetInt32());
        Assert.Equal(1, r.GetProperty("blue").GetInt32());
        // Resume lifts the pause and starts the pool (POST /pool/resume), never the refused "Run pool".
        Assert.Equal(["resume"], Strings(r.GetProperty("calls")));
        Assert.Contains("pool run started", r.GetProperty("toast").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void After_Pause_now_the_page_offers_Resume_and_no_Run_pool()
    {
        var r = Run("pauseNow");
        Assert.DoesNotContain("Run pool", string.Join(" ", Strings(r.GetProperty("actions"))));
        Assert.Contains("started work is saved", r.GetProperty("say").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Pausing_keeps_Pause_now_in_the_menu()
    {
        Assert.Equal(["Pause now"], Strings(Run("pausing").GetProperty("menu")));
        Assert.Empty(Strings(Run("pauseNow").GetProperty("menu")));
    }

    [Fact]
    public void A_working_run_has_nothing_blue_Pause_outlined_and_Pause_now_in_the_menu_after_a_confirm()
    {
        var r = Run("running");
        Assert.Equal("running", r.GetProperty("state").GetString());
        Assert.Equal("", r.GetProperty("say").GetString());
        Assert.False(r.GetProperty("sayDrawn").GetBoolean());
        Assert.False(r.GetProperty("stateChip").GetBoolean());
        Assert.Equal(["Pause (outlined)"], Strings(r.GetProperty("actions")));
        Assert.Equal(0, r.GetProperty("blue").GetInt32());
        Assert.Equal(["Pause now"], Strings(r.GetProperty("menu")));
        Assert.True(r.GetProperty("asked").GetBoolean());
        Assert.Equal(["pause {}", "pause {\"now\":true}"], Strings(r.GetProperty("calls")));
    }

    [Fact]
    public void A_paused_pool_and_an_idle_pool_with_a_queue_still_draw_the_chip_and_the_sentence()
    {
        var paused = Run("pauseNow");
        Assert.True(paused.GetProperty("stateChip").GetBoolean());
        Assert.True(paused.GetProperty("sayDrawn").GetBoolean());
        Assert.Equal("paused", paused.GetProperty("state").GetString());
        Assert.Equal(1, paused.GetProperty("resumes").GetInt32());
        var idle = Run("idle");
        Assert.Equal("idle", idle.GetProperty("state").GetString());
        Assert.True(idle.GetProperty("stateChip").GetBoolean());
        Assert.True(idle.GetProperty("sayDrawn").GetBoolean());
        Assert.Equal(["Run pool (blue)"], Strings(idle.GetProperty("actions")));
    }

    [Fact]
    public void A_signed_out_pause_has_exactly_one_Sign_in_and_the_account_link()
    {
        var r = Run("resumeAccount");
        Assert.Equal("signed-out", r.GetProperty("state").GetString());
        Assert.Equal(["Settings → account", "Sign in (blue)"], Strings(r.GetProperty("actions")));
        Assert.Equal(1, r.GetProperty("signIns").GetInt32());
        Assert.Equal(0, r.GetProperty("resumes").GetInt32());
    }

    [Fact]
    public void An_empty_queue_has_one_Pick_tasks_the_blue_step()
    {
        var r = Run("empty");
        Assert.Equal("empty", r.GetProperty("state").GetString());
        Assert.Equal(["Pick tasks (blue)"], Strings(r.GetProperty("actions")));
        Assert.Equal(1, r.GetProperty("pickTasks").GetInt32());
    }

    [Fact]
    public void A_running_row_is_stopped_from_its_menu_after_a_confirm()
    {
        var r = Run("slotStop");
        Assert.Equal(["Open in Pipeline", "Live log", "Stop this task"], Strings(r.GetProperty("items")));
        Assert.True(r.GetProperty("asked").GetBoolean());
        Assert.Empty(Strings(r.GetProperty("callsBefore")));
        Assert.Equal(["stop 11"], Strings(r.GetProperty("calls")));
    }

    [Fact]
    public void A_queued_row_is_removed_with_Undo_that_puts_it_back_in_its_place()
    {
        var r = Run("remove");
        Assert.Equal(["Move to the top", "Open in Pipeline", "Remove from the pool"], Strings(r.GetProperty("items")));
        Assert.Equal(["11", "13", "14"], Strings(r.GetProperty("idsAfterRemove")));
        Assert.True(r.GetProperty("undo").GetBoolean());
        Assert.Equal(["remove 12", "add 12"], Strings(r.GetProperty("calls")));
        Assert.Equal([("12", 2)], Moves(r));
        Assert.Equal(["11", "12", "13", "14"], Strings(r.GetProperty("ids")));
    }

    [Fact]
    public void A_queued_row_moves_to_the_top_and_the_first_row_has_no_Move_to_the_top()
    {
        var r = Run("top");
        Assert.Equal([("13", 1)], Moves(r));
        Assert.Equal(["13", "11", "12", "14"], Strings(r.GetProperty("ids")));
        Assert.Equal(["Open in Pipeline", "Remove from the pool"], Strings(r.GetProperty("firstItems")));
    }

    [Fact]
    public void A_row_that_needs_a_person_has_Answer_to_the_Inbox()
    {
        Assert.Equal("Answer ↗ -> #/p/demo/inbox", Run("needsAnswer").GetProperty("answer").GetString());
    }

    // ----- the dashboard card -----

    [Fact]
    public void The_header_has_the_name_the_state_one_sentence_and_one_step()
    {
        var r = Run("dash");
        var header = r.GetProperty("header").GetString()!;
        Assert.StartsWith("Pool", header);
        Assert.DoesNotContain("Updated", header); // the live indicator moved into the page header (task 654)
        Assert.Equal(["Run pool (blue)"], Strings(r.GetProperty("actions")));
        // started, branch, final PR and merged count stay in the dashboard
        foreach (var gone in new[] { "started", "integration/", "Final PR", "merged" }) Assert.DoesNotContain(gone, header);
    }

    [Fact]
    public void The_dashboard_is_one_card_with_one_number_a_legend_that_links_and_four_tiles_and_nothing_after_them()
    {
        var r = Run("dashOk");
        var dash = r.GetProperty("dash").GetString()!;
        Assert.Contains("38%", dash);
        Assert.Contains("3 of 8 tasks done", dash);
        Assert.Equal(["Slots", "This run", "Waiting for you", "Agent runs today"], Strings(r.GetProperty("tiles")));
        // Task 1257: with nothing to do the card ends with the tiles; the branch and the other facts are in Settings in effect.
        Assert.Equal(0, r.GetProperty("afterTiles").GetInt32());
        Assert.Equal(0, r.GetProperty("todo").GetInt32());
        Assert.True(r.GetProperty("accountHidden").GetBoolean());
        var facts = r.GetProperty("facts").GetString()!;
        Assert.Contains("Integration branchintegration/x", facts);
        Assert.DoesNotContain("Started", dash + facts);
        Assert.DoesNotContain("no integration branch", dash + facts);
        Assert.DoesNotContain("pool-meta", dash);
        // the legend is the only list of counts; each count is a link or a filter
        var legend = Strings(r.GetProperty("legend"));
        Assert.Contains("3 done -> #/p/demo/pipeline", legend);
        Assert.Contains("0 running -> #/p/demo/pipeline/running", legend);
        Assert.Contains("2 wait for you -> #/p/demo/inbox", legend);
        Assert.Contains("1 wait for another task (filter)", legend);
        Assert.Contains("2 wait for a slot (filter)", legend);
        // the removed parts
        foreach (var gone in new[] { "plus ", "not in the estimate", "in the Inbox", "Queue", "Done" }) Assert.DoesNotContain(gone, dash);
    }

    [Fact]
    public void Without_a_problem_there_is_no_warning_strip_and_with_one_the_strip_has_a_Why_link()
    {
        var ok = Run("dashOk");
        Assert.Equal(JsonValueKind.Null, ok.GetProperty("strip").ValueKind);
        Assert.Equal(0, ok.GetProperty("why").GetInt32());
        var bad = Run("dash");
        Assert.Contains("Self-check 10 min ago: 3 of 4 slots idle.", bad.GetProperty("strip").GetString());
        Assert.Equal(1, bad.GetProperty("why").GetInt32());
    }

    [Fact]
    public void Waiting_for_you_is_one_link_to_the_Inbox_with_the_number_and_no_extra_words()
    {
        var r = Run("dashOk");
        Assert.Equal("#/p/demo/inbox", r.GetProperty("youHref").GetString());
        Assert.Equal("Waiting for you2#11, #12", r.GetProperty("youTile").GetString());
    }

    [Fact]
    public void A_waiting_legend_count_narrows_the_queue_and_a_chip_takes_the_filter_off()
    {
        var r = Run("dashOk");
        Assert.Equal(["13"], Strings(r.GetProperty("filtered")));
        Assert.Equal("waiting for another task ×", r.GetProperty("chip").GetString());
    }

    [Fact]
    public void A_parked_dependent_names_the_task_it_waits_on_as_a_link_to_that_task()
    {
        var r = Run("dashOk");
        Assert.Equal("Waits for #99", r.GetProperty("waitsChip").GetString());
        Assert.Equal("#99 -> #/p/demo/pipeline/99", r.GetProperty("waitsLink").GetString());
    }

    [Fact]
    public void Queue_rows_have_a_handle_and_no_menu()
    {
        var r = Run("shape");
        Assert.Equal(["11", "12", "13", "14"], Strings(r.GetProperty("ids")));
        Assert.Equal(4, r.GetProperty("handles").GetInt32());
        Assert.Equal(0, r.GetProperty("menus").GetInt32());
    }

    // ----- drag and drop -----

    [Fact]
    public void Dragging_a_row_down_saves_the_order_through_the_move_endpoint_at_the_place_of_the_row_it_lands_on()
    {
        var r = Run("drag");
        Assert.Equal([("11", 3)], Moves(r));
        Assert.Equal(["12", "13", "11", "14"], Strings(r.GetProperty("ids")));
    }

    [Fact]
    public void Dragging_a_row_up_to_the_top_takes_the_first_place()
    {
        var r = Run("dragUp");
        Assert.Equal([("14", 1)], Moves(r));
        Assert.Equal(["14", "11", "12", "13"], Strings(r.GetProperty("ids")));
    }

    [Fact]
    public void While_dragging_the_row_lifts_and_a_line_shows_where_it_lands_then_both_go()
    {
        var r = Run("dragLine");
        Assert.True(r.GetProperty("lifted").GetBoolean());
        Assert.Equal(["14:before"], Strings(r.GetProperty("marked")));
        Assert.Equal(0, r.GetProperty("after").GetInt32());
    }

    [Fact]
    public void A_click_or_a_drop_in_the_same_place_calls_nothing()
    {
        var r = Run("noMove");
        Assert.Empty(Moves(r));
        Assert.Equal(["11", "12", "13", "14"], Strings(r.GetProperty("ids")));
    }

    // ----- keyboard -----

    [Fact]
    public void Alt_Down_moves_the_focused_row_one_place_and_keeps_the_focus_on_it()
    {
        var r = Run("keyDown");
        Assert.True(r.GetProperty("prevented").GetBoolean());
        Assert.Equal([("11", 2)], Moves(r));
        Assert.Equal(["12", "11", "13", "14"], Strings(r.GetProperty("ids")));
        Assert.Equal("11", r.GetProperty("focus").GetString());
    }

    [Fact]
    public void Alt_Up_moves_one_place_up_and_Alt_Home_to_the_top()
    {
        var up = Run("keyUp");
        Assert.Equal([("13", 2)], Moves(up));
        Assert.Equal(["11", "13", "12", "14"], Strings(up.GetProperty("ids")));
        var home = Run("keyHome");
        Assert.Equal([("14", 1)], Moves(home));
        Assert.Equal(["14", "11", "12", "13"], Strings(home.GetProperty("ids")));
    }

    [Fact]
    public void The_keys_do_nothing_at_the_ends_and_without_Alt()
    {
        Assert.Empty(Moves(Run("keyEdge")));
        Assert.Empty(Moves(Run("noAlt")));
    }

    // ----- errors -----

    [Fact]
    public void When_the_move_fails_the_row_goes_back_and_a_toast_says_why()
    {
        var r = Run("error");
        Assert.Equal(2, Moves(r).Length); // the drag and the key each tried once
        Assert.Equal(["11", "12", "13", "14"], Strings(r.GetProperty("ids")));
        Assert.Equal(["11", "12", "13", "14"], Strings(r.GetProperty("idsAfterKey")));
        Assert.Equal("The pool is busy.", r.GetProperty("toast").GetString());
        Assert.Equal("The pool is busy.The pool is busy.", r.GetProperty("toastAfterKey").GetString());
    }

    // ----- #830: task signals are read in the Inbox, the card only links there -----

    [Theory]
    [InlineData("signals2", "2 signals in the Inbox")]
    [InlineData("signals1", "1 signal in the Inbox")]
    public void The_signals_are_the_second_part_of_the_Waiting_tile_which_is_a_link_also_at_count_0(string scenario, string words)
    {
        var r = Run(scenario);
        Assert.Equal("Waiting for you0" + words, r.GetProperty("tile").GetString());
        Assert.Equal("A", r.GetProperty("tag").GetString());
        Assert.Equal("#/p/demo/inbox", r.GetProperty("href").GetString());
        Assert.Equal("Open the Inbox", r.GetProperty("title").GetString());
        Assert.False(r.GetProperty("att").GetBoolean());
        Assert.DoesNotContain("pool-signal-link", r.GetProperty("dash").GetString());
        Assert.Equal(0, r.GetProperty("lines").GetInt32());
        Assert.DoesNotContain("Task #", r.GetProperty("dash").GetString());
    }

    [Fact]
    public void With_no_signal_item_the_card_says_nothing_about_signals()
    {
        var r = Run("signals0");
        Assert.Equal("DIV", r.GetProperty("tag").GetString());
        Assert.Equal("Waiting for you0nothing needs you", r.GetProperty("tile").GetString());
        Assert.Equal(0, r.GetProperty("lines").GetInt32());
        Assert.DoesNotContain("Task #", r.GetProperty("dash").GetString());
        Assert.DoesNotContain("in the Inbox", r.GetProperty("dash").GetString());
    }

    // ----- the self-check strip is the first thing in the card -----

    [Fact]
    public void A_self_check_warning_is_the_first_thing_in_the_card_and_its_row_only_says_the_verdict()
    {
        var r = Run("dashWarn");
        Assert.Equal(["pool-selfcheck-warning", "pool-progress", "pool-tiles"], Strings(r.GetProperty("order")));
        Assert.Contains("Self-check 10 min ago: 3 of 4 slots idle", r.GetProperty("warning").GetString());
        Assert.Equal("10 min ago, warning", r.GetProperty("row").GetString());
    }

    [Fact]
    public void A_self_check_problem_is_the_first_thing_in_the_card_too()
    {
        var text = Run("dash").GetProperty("dash").GetString()!;
        Assert.StartsWith("Self-check 10 min ago:", text);
    }
}