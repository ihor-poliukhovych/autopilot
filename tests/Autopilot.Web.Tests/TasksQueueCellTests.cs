using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>
/// #639: the Triage cell of a Tasks row is one status chip, one grey reason line and one action. The mapping runs in Node, so without Node these tests fail.
/// </summary>
public sealed class TasksQueueCellTests
{
    private static JsonElement Eval(string expression)
    {
        var module = new Uri(WwwrootFiles.FullPath("js/tasks-table.js")).AbsoluteUri;
        ProcessStartInfo info = new("node") { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add("--input-type=module");
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add($"import * as m from '{module}'; console.log(JSON.stringify({expression}));");
        Process process;
        try { process = Process.Start(info)!; }
        catch (Win32Exception e) { throw new Xunit.Sdk.XunitException("Node is required for these checks and was not found: " + e.Message); }
        using (process)
        {
            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, error);
            return JsonDocument.Parse(output).RootElement.Clone();
        }
    }

    [Fact]
    public void A_row_with_a_stale_verdict_and_a_failed_triage_shows_one_chip_one_reason_and_one_action()
    {
        var v = Eval("m.triageCellView({ id: '7', triage: { label: 'needs-human', stale: true } }, { status: 'failed', isActive: false })");
        // Task 646: the chip keeps the verdict ("Needs you"); a verdict from older rules gets the refresh mark, not the words "Stale triage".
        Assert.Equal("Needs you", v.GetProperty("chip").GetString());
        Assert.Equal("The task changed since triage. Triage again to refresh.", v.GetProperty("mark").GetString());
        Assert.StartsWith("Triage failed.", v.GetProperty("reason").GetString());
        Assert.Equal("again", v.GetProperty("action").GetString());
    }

    [Fact]
    public void Other_rows_say_one_thing_and_offer_the_right_action()
    {
        var fresh = Eval("m.triageCellView({ id: '1', triage: { label: 'agent-ready' } }, null)");
        Assert.Equal("Ready", fresh.GetProperty("chip").GetString());
        Assert.Equal("", fresh.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, fresh.GetProperty("action").ValueKind);
        var none = Eval("m.triageCellView({ id: '2' }, null)");
        Assert.Equal("Not triaged", none.GetProperty("chip").GetString());
        var older = Eval("m.triageCellView({ id: '4', triage: { label: 'agent-ready', stale: true, rulesChanged: true } }, null)");
        Assert.Equal("Ready", older.GetProperty("chip").GetString());
        Assert.Equal("Triaged under older rules. Triage again to refresh.", older.GetProperty("mark").GetString());
        Assert.Equal("run", none.GetProperty("action").GetString());
        var running = Eval("m.triageCellView({ id: '2', triage: { stale: true } }, { isActive: true })");
        Assert.Equal(JsonValueKind.Null, running.GetProperty("action").ValueKind);
        var closed = Eval("m.triageCellView({ id: '3', closed: true, triage: { stale: true } }, null)");
        Assert.Equal(JsonValueKind.Null, closed.GetProperty("action").ValueKind);
    }

    [Fact]
    public void No_loose_stale_or_triage_failed_word_is_ever_a_chip_or_a_reason()
    {
        var rows = Eval("[{ triage: { stale: true } }, { triage: { label: 'agent-ready' } }, {}].flatMap(i => [null, { status: 'failed' }, { isActive: true }].map(j => m.triageCellView(i, j)))");
        foreach (var r in rows.EnumerateArray())
            foreach (var part in new[] { "chip", "reason" })
                Assert.DoesNotMatch(@"^(stale|triage failed)\.?$", r.GetProperty(part).GetString()!.Trim().ToLowerInvariant());
    }

    [Fact]
    public void The_cell_draws_one_chip_and_no_button()
    {
        var js = WwwrootFiles.Read("js/tasks-table.js");
        Assert.Single(Regex.Matches(js, "'data-part': 'tri-chip'"));
        Assert.Empty(Regex.Matches(js, "'data-part': 'tri-refresh'")); // #860: no button in a row
        Assert.DoesNotContain("Stale triage", js);
        Assert.DoesNotContain("tt-note", js);
        Assert.DoesNotContain("tt-stale", js);
        Assert.DoesNotContain("onTriage", js);
    }
}
