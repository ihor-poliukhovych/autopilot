using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>
/// #634 and #633: a Pool queue row is one status chip, one grey reason line and one action, and the Pool header
/// line is one list of items that wraps between items. The mapping runs in Node, so without Node these tests fail.
/// </summary>
public sealed class PoolQueueRowTests
{
    private static JsonElement Eval(string expression)
    {
        var module = new Uri(WwwrootFiles.FullPath("js/poolstatus.js")).AbsoluteUri;
        ProcessStartInfo info = new("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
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
    public void A_row_with_a_stale_verdict_and_a_failed_triage_has_one_chip_one_reason_and_one_action()
    {
        var v = Eval("m.queueRowView({ id: '7', readiness: 'stale' }, null, null)");
        Assert.Equal("Needs a person", v.GetProperty("chip").GetString());
        Assert.Equal("The earlier verdict is out of date.", v.GetProperty("reason").GetString());
        Assert.Equal("triage", v.GetProperty("action").GetString());
        Assert.True(v.GetProperty("again").GetBoolean());
        var failed = Eval("m.queueRowView({ id: '7', readiness: 'triage failed' }, null, null)");
        Assert.Equal("Triage failed; the earlier verdict is out of date.", failed.GetProperty("reason").GetString());
        Assert.Equal("triage", failed.GetProperty("action").GetString());
    }

    [Fact]
    public void The_word_stale_is_never_shown_alone_in_a_chip_or_a_reason()
    {
        var rows = Eval("['stale', 'triage failed', 'stale triage', 'ready', 'needs an answer', 'not triaged', 'parked'].map(w => m.queueRowView({ id: '1', readiness: w }, null, null))");
        foreach (var r in rows.EnumerateArray())
        {
            foreach (var part in new[] { "chip", "reason" })
                Assert.DoesNotMatch(@"^(stale|triage failed)\.?$", r.GetProperty(part).GetString()!.Trim().ToLowerInvariant());
        }
    }

    [Fact]
    public void A_row_that_waits_for_a_person_has_a_short_chip_and_the_long_text_as_the_reason()
    {
        var v = Eval("m.queueRowView({ id: '3', readiness: 'needs an answer' }, null, { code: 'question', group: 'you', text: 'your answer needed: triage asked a question' })");
        Assert.Equal("Needs a person", v.GetProperty("chip").GetString());
        Assert.Equal("Your answer needed: triage asked a question.", v.GetProperty("reason").GetString());
        Assert.Equal("answer", v.GetProperty("action").GetString()); // #858: "Answer ↗" to the Inbox
        var running = Eval("m.queueRowView({ id: '3', readiness: 'ready' }, { state: 'running' }, null)");
        Assert.Equal("Running", running.GetProperty("chip").GetString());
        Assert.Equal("", running.GetProperty("reason").GetString());
        var back = Eval("m.queueRowView({ id: '3', readiness: 'ready' }, { state: 'interrupted' }, null)");
        Assert.Equal("putback", back.GetProperty("action").GetString());
    }

    [Fact]
    public void The_queue_row_draws_one_chip_one_reason_and_at_most_one_action_and_triages_with_the_existing_call()
    {
        var js = WwwrootFiles.Read("js/pool.js");
        var row = js[js.IndexOf("const v = queueRowView(", StringComparison.Ordinal)..js.IndexOf("list.addEventListener('keydown'", StringComparison.Ordinal)];
        Assert.Single(Regex.Matches(row, "data-part': 'pool-q-chip'")); // #648: one short note, the reason is in the row's tooltip
        Assert.DoesNotContain("pool-q-reason", row);
        Assert.Equal(3, Regex.Matches(row, "'data-part': 'pool-q-action'").Count); // the one action is Put back, Triage or Answer ↗, never two
        Assert.Contains("/tasks/${encodeURIComponent(id)}/triage", js);
    }

    [Fact]
    public void The_header_line_is_a_list_of_items_that_wrap_between_items_and_the_final_PR_is_a_plain_link()
    {
        var js = WwwrootFiles.Read("js/pool.js");
        var css = WwwrootFiles.Read("app.css");
        Assert.Contains("h('ul', { class: 'pool-meta meta', 'data-part': 'pool-meta' }", js);
        Assert.DoesNotContain("' · '", js[js.IndexOf("pool-meta", StringComparison.Ordinal)..js.IndexOf("// ----- running now", StringComparison.Ordinal)]);
        Assert.Matches(@"\.pool-meta\s*\{[^}]*display: flex; flex-wrap: wrap", css);
        Assert.Matches(@"\.pool-meta > li\s*\{[^}]*white-space: nowrap", css);
        Assert.Matches(@"\.pool-meta > li:not\(:last-child\)::after\s*\{[^}]*content: ""·""", css);
        var pr = WwwrootFiles.Read("js/poolintegration.js");
        Assert.Contains("h('a', { class: 'pool-final-pr', 'data-part': 'final-pr', href: i.finalPrUrl", pr);
        Assert.Contains("'Final PR (draft) ↗'", pr);
        Assert.DoesNotContain("](", pr[pr.IndexOf("finalPrControl", StringComparison.Ordinal)..pr.IndexOf("mergedTasks", StringComparison.Ordinal)]);
    }
}
