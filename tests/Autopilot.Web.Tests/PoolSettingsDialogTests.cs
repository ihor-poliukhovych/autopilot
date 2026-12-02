using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// #618: the pool settings are edited in a modal dialog. Each test runs one scenario of
/// tests/Autopilot.Web.Tests/js/pool-dialog-harness.mjs in Node. The scenarios named "page-..." run the real pool.js
/// (Change button, the live indicator's refresh, the real Save and Close); the others run the dialog and the settings
/// fields on their own. Without Node the tests fail: they must never pass without checking anything.
/// </summary>
public sealed class PoolSettingsDialogTests
{
    private static JsonElement Run(string scenario)
    {
        var harness = KnowledgePageTests.Find("tests", "Autopilot.Web.Tests", "js", "pool-dialog-harness.mjs");
        var js = KnowledgePageTests.Find("src", "Autopilot.Web", "wwwroot", "js");
        var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        foreach (var arg in new[] { harness, scenario, js }) info.ArgumentList.Add(arg);
        Process process;
        try { process = Process.Start(info)!; }
        catch (Win32Exception e) { throw new Xunit.Sdk.XunitException("Node is required to run the pool dialog checks and was not found: " + e.Message); }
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
    public void Open_shows_a_modal_dialog_with_every_setting_hint_and_Save_and_Close_and_nothing_in_the_card()
    {
        var r = Run("open");
        Assert.Equal("dialog", r.GetProperty("role").GetString());
        Assert.Equal("true", r.GetProperty("modal").GetString());
        Assert.True(r.GetProperty("open").GetBoolean());
        Assert.True(r.GetProperty("inBody").GetBoolean());
        Assert.All(r.GetProperty("ids").EnumerateArray(), x => Assert.True(x.GetBoolean()));
        Assert.All(r.GetProperty("hints").EnumerateArray(), x => Assert.True(x.GetBoolean()));
        Assert.Equal(8, r.GetProperty("ids").GetArrayLength());
        Assert.True(r.GetProperty("focusInside").GetBoolean());
        Assert.True(r.GetProperty("errorsHidden").GetBoolean());
        Assert.Equal("Save", r.GetProperty("saveText").GetString());
        Assert.Equal("Close", r.GetProperty("closeText").GetString());
        Assert.True(r.GetProperty("hotRowHidden").GetBoolean());
        Assert.Equal(0, r.GetProperty("sent").GetInt32());
        Assert.False(r.GetProperty("cardHasEditor").GetBoolean());
    }

    [Fact]
    public void Save_sends_one_request_with_only_the_changed_fields_then_closes_and_returns_the_focus()
    {
        var r = Run("save");
        Assert.Equal(0, r.GetProperty("sentBeforeSave").GetInt32());
        var sent = r.GetProperty("sent");
        Assert.Equal(1, sent.GetArrayLength());
        var change = sent[0];
        Assert.Equal(3, change.GetProperty("concurrency").GetInt32());
        Assert.True(change.GetProperty("unattended").GetBoolean());
        Assert.Equal(12, change.GetProperty("maxAgentRuns").GetInt32());
        Assert.Equal(3, change.EnumerateObject().Count());
        Assert.False(r.GetProperty("open").GetBoolean());
        Assert.False(r.GetProperty("inBody").GetBoolean());
        Assert.Equal(0, r.GetProperty("discardAsked").GetInt32());
        Assert.Equal(1, r.GetProperty("refreshed").GetInt32());
        Assert.True(r.GetProperty("focusOnChange").GetBoolean());
    }

    [Fact]
    public void A_wrong_number_or_a_server_refusal_shows_in_the_dialog_keeps_it_open_and_keeps_the_values()
    {
        var r = Run("validation");
        var wrong = r.GetProperty("wrong");
        Assert.Equal(0, wrong.GetProperty("sent").GetInt32());
        Assert.True(wrong.GetProperty("open").GetBoolean());
        Assert.False(wrong.GetProperty("errorsHidden").GetBoolean());
        Assert.Contains("Stop at usage limit", wrong.GetProperty("errors").GetString());
        Assert.Equal("500", wrong.GetProperty("value").GetString());

        var server = r.GetProperty("server");
        Assert.Equal(0, server.GetProperty("sent").GetInt32());
        Assert.True(server.GetProperty("open").GetBoolean());
        Assert.Equal("pool.concurrency must be between 1 and 4.", server.GetProperty("errors").GetString());
        Assert.Equal("70", server.GetProperty("value").GetString());

        // Save again once the server accepts: the same values go out and the dialog closes.
        var final = r.GetProperty("final");
        Assert.False(final.GetProperty("open").GetBoolean());
        Assert.Equal(70, final.GetProperty("sent")[0].GetProperty("stopAtUsagePercent").GetInt32());
    }

    [Fact]
    public void Close_and_Escape_ask_first_only_when_there_are_unsaved_changes()
    {
        var r = Run("close");
        var clean = r.GetProperty("clean");
        Assert.False(clean.GetProperty("open").GetBoolean());
        Assert.Equal(0, clean.GetProperty("asked").GetInt32());
        Assert.True(clean.GetProperty("prevented").GetBoolean()); // the browser's own close is held back
        Assert.True(clean.GetProperty("focusOnChange").GetBoolean());

        var keep = r.GetProperty("keepEditing");
        Assert.True(keep.GetProperty("open").GetBoolean());
        Assert.Equal(1, keep.GetProperty("asked").GetInt32());
        Assert.Equal("9", keep.GetProperty("value").GetString());

        var escape = r.GetProperty("escapeAsked");
        Assert.True(escape.GetProperty("open").GetBoolean());
        Assert.Equal(2, escape.GetProperty("asked").GetInt32());

        var discarded = r.GetProperty("discarded");
        Assert.False(discarded.GetProperty("open").GetBoolean());
        Assert.Equal(3, discarded.GetProperty("asked").GetInt32());
        Assert.Equal(0, discarded.GetProperty("sent").GetInt32());
        Assert.True(discarded.GetProperty("focusOnChange").GetBoolean());
    }

    [Fact]
    public void Tab_and_Shift_Tab_wrap_inside_the_dialog_and_the_last_control_is_Save()
    {
        var r = Run("trap");
        Assert.True(r.GetProperty("forward").GetBoolean());
        Assert.True(r.GetProperty("toFirst").GetBoolean());
        Assert.True(r.GetProperty("back").GetBoolean());
        Assert.True(r.GetProperty("toLast").GetBoolean());
        Assert.Equal("pool-dlg-save", r.GetProperty("lastIsSave").GetString());
    }

    [Fact]
    public void The_hot_files_row_and_the_overlap_hint_follow_the_choice_without_closing_the_dialog()
    {
        var r = Run("overlap");
        Assert.True(r.GetProperty("before").GetBoolean());
        Assert.False(r.GetProperty("after").GetBoolean());
        Assert.Contains("hot file", r.GetProperty("hint").GetString());
        var change = r.GetProperty("change");
        Assert.Equal("serial-list", change.GetProperty("overlap").GetString());
        Assert.Equal(2, change.GetProperty("serialPaths").GetArrayLength());
    }

    [Fact]
    public void Live_refresh_with_the_dialog_open_leaves_the_dialog_and_its_values_alone_and_the_card_updates_after_it_closes()
    {
        var r = Run("refresh");
        Assert.True(r.GetProperty("sameDialog").GetBoolean());
        Assert.True(r.GetProperty("open").GetBoolean());
        Assert.True(r.GetProperty("sameInput").GetBoolean());
        Assert.Equal("9", r.GetProperty("value").GetString());
        Assert.True(r.GetProperty("dirty").GetBoolean());
    }

    [Fact]
    public void Scheduling_and_cancelling_inside_the_dialog_repaint_the_schedule_block_and_keep_the_draft()
    {
        var r = Run("page-schedule");
        var before = r.GetProperty("before");
        Assert.Equal("Not scheduled", before.GetProperty("hint").GetString());
        Assert.Equal(0, before.GetProperty("cancel").GetInt32());

        var scheduled = r.GetProperty("scheduled");
        Assert.Equal(1, scheduled.GetProperty("calls").GetInt32());
        Assert.StartsWith("Every day 02:00", scheduled.GetProperty("hint").GetString());
        Assert.Equal(1, scheduled.GetProperty("cancel").GetInt32());
        Assert.True(scheduled.GetProperty("behindRead").GetBoolean());
        Assert.True(scheduled.GetProperty("open").GetBoolean());
        Assert.Equal("9", scheduled.GetProperty("value").GetString());
        Assert.True(scheduled.GetProperty("checked").GetBoolean());

        var cancelled = r.GetProperty("cancelled");
        Assert.Equal(2, cancelled.GetProperty("calls").GetInt32());
        Assert.Equal("Not scheduled", cancelled.GetProperty("hint").GetString());
        Assert.Equal(0, cancelled.GetProperty("cancel").GetInt32());
        Assert.True(cancelled.GetProperty("open").GetBoolean());
        Assert.True(cancelled.GetProperty("sameDialog").GetBoolean());
        Assert.Equal("9", cancelled.GetProperty("value").GetString());
        Assert.True(cancelled.GetProperty("checked").GetBoolean());
        Assert.Equal(0, cancelled.GetProperty("sent").GetInt32());
    }

    [Fact]
    public void Page_Change_opens_the_dialog_from_the_real_Pool_page_and_the_card_has_no_editor()
    {
        var r = Run("page-open");
        var before = r.GetProperty("before");
        Assert.False(before.GetProperty("dialog").GetBoolean());
        Assert.False(before.GetProperty("cardEditor").GetBoolean());
        Assert.Equal("dialog", before.GetProperty("haspopup").GetString());
        Assert.Equal("dialog", r.GetProperty("role").GetString());
        Assert.Equal("true", r.GetProperty("modal").GetString());
        Assert.True(r.GetProperty("open").GetBoolean());
        Assert.True(r.GetProperty("focusInside").GetBoolean());
        Assert.True(r.GetProperty("hasFields").GetBoolean());
        Assert.False(r.GetProperty("cardEditor").GetBoolean());
    }

    [Fact]
    public void Page_refresh_while_the_dialog_is_open_keeps_the_same_dialog_and_unsaved_values_and_the_card_follows_after_close()
    {
        var r = Run("page-refresh");
        var during = r.GetProperty("during");
        Assert.Equal(2, during.GetProperty("read").GetInt32()); // the real page read twice
        Assert.True(during.GetProperty("sameDialog").GetBoolean());
        Assert.True(during.GetProperty("open").GetBoolean());
        Assert.True(during.GetProperty("sameInput").GetBoolean());
        Assert.Equal("9", during.GetProperty("value").GetString());
        Assert.True(during.GetProperty("checked").GetBoolean());
        Assert.True(during.GetProperty("focusInside").GetBoolean());

        Assert.Equal("Discard unsaved changes?", r.GetProperty("askTitle").GetString());
        var after = r.GetProperty("afterClose");
        Assert.True(after.GetProperty("gone").GetBoolean());
        Assert.Contains("2 of 4", after.GetProperty("card").GetString());
        Assert.True(after.GetProperty("focusOnChange").GetBoolean());
        Assert.Equal(0, r.GetProperty("sent").GetInt32());
    }

    [Fact]
    public void Page_Save_shows_a_wrong_number_and_a_server_refusal_in_the_dialog_then_saves_and_updates_the_card()
    {
        var r = Run("page-save");
        var wrong = r.GetProperty("wrong");
        Assert.Equal(0, wrong.GetProperty("sent").GetInt32());
        Assert.True(wrong.GetProperty("open").GetBoolean());
        Assert.False(wrong.GetProperty("errorsHidden").GetBoolean());
        Assert.Contains("Stop at usage limit", wrong.GetProperty("errors").GetString());
        Assert.Equal("500", wrong.GetProperty("value").GetString());

        var refused = r.GetProperty("refused");
        Assert.True(refused.GetProperty("open").GetBoolean());
        Assert.Equal("pool.concurrency must be between 1 and 4.", refused.GetProperty("errors").GetString());
        Assert.Equal("70", refused.GetProperty("value").GetString());

        var saved = r.GetProperty("saved");
        Assert.Equal(1, saved.GetProperty("sent").GetArrayLength());
        Assert.True(saved.GetProperty("gone").GetBoolean());
        Assert.True(saved.GetProperty("focusOnChange").GetBoolean());
        Assert.Contains("70", saved.GetProperty("card").GetString());
    }
}
