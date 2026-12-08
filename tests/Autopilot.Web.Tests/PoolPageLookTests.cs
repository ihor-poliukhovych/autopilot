using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// #574, part 5 of the GoOps look: the Pool page with tiles, slots with their own stepper, the queue, events and the
/// settings in effect; with the honest waiting counts of #523 and the estimate of #525. The mapping runs in Node.
/// </summary>
public sealed class PoolPageLookTests
{
    private static string Js(string file) => WwwrootFiles.Read("js/" + file);

    internal static JsonElement? EvalPublic(string expression) => Eval(expression);

    private static JsonElement? Eval(string expression)
    {
        var module = new Uri(WwwrootFiles.FullPath("js/poolstatus.js")).AbsoluteUri;
        var names = new Uri(WwwrootFiles.FullPath("js/stepnames.js")).AbsoluteUri;
        var script = $"import * as m from '{module}'; import {{ setStepRegistry }} from '{names}'; setStepRegistry({WwwrootFiles.StepRegistryJson}); console.log(JSON.stringify({expression}));";
        ProcessStartInfo info = new("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        info.ArgumentList.Add("--input-type=module");
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add(script);
        Process? started;
        try { started = Process.Start(info); }
        catch (System.ComponentModel.Win32Exception) { return null; }

        using var process = started ?? throw new InvalidOperationException("node did not start");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return JsonDocument.Parse(output).RootElement.Clone();
    }

    private const string Waiting = "{ status: 'Running', subStatus: 'Working', parked: [{}, {}, {}, {}], queue: Array.from({ length: 20 }, (_, i) => ({ id: String(i), readiness: 'ready' })), slots: [{ id: '0', state: 'running' }], waitCounts: { you: 2, otherTask: 9, slot: 6, pool: 2 } }";

    [Fact]
    public void Waiting_for_you_counts_only_the_tasks_that_need_a_person()
    {
        var count = Eval($"m.waitingCount({Waiting})");
        if (count is null) return;
        Assert.Equal(2, count.Value.GetInt32());
    }

    [Fact]
    public void The_other_groups_are_chips_next_to_Running_and_a_line_under_the_bar()
    {
        var chips = Eval($"m.waitChips({Waiting}).map(c => c.text + ':' + c.group)");
        if (chips is null) return;
        Assert.Equal(["9 waiting for another task:otherTask", "6 waiting for a slot:slot", "2 held by the pool:pool"], chips.Value.EnumerateArray().Select(c => c.GetString()));
        Assert.Equal("2 waiting for you · 9 waiting for another task · 6 waiting for a slot · 2 held by the pool", Eval($"m.waitLine({Waiting})")!.Value.GetString());
    }

    [Fact]
    public void The_bar_has_one_segment_per_group_and_keeps_the_old_totals()
    {
        var seg = Eval($"m.progressSegments({Waiting})");
        if (seg is null) return;
        var s = seg.Value;
        Assert.Equal(1, s.GetProperty("running").GetInt32());
        Assert.Equal(2, s.GetProperty("you").GetInt32());
        Assert.Equal(9, s.GetProperty("other").GetInt32());
        Assert.Equal(6, s.GetProperty("slot").GetInt32());
        Assert.Equal(2, s.GetProperty("pool").GetInt32());
        Assert.Equal(2, s.GetProperty("waiting").GetInt32());
        Assert.Equal(17, s.GetProperty("queued").GetInt32());
        var css = WwwrootFiles.Read("app.css");
        Assert.Contains(".pool-seg-you { background: var(--amber); }", css);
        foreach (var group in new[] { "other", "slot", "pool" })
        {
            var rule = css[css.IndexOf($".pool-seg-{group} {{", StringComparison.Ordinal)..];
            Assert.DoesNotContain("amber", rule[..rule.IndexOf('}')]);
        }
    }

    [Fact]
    public void The_estimate_says_percent_time_left_range_and_what_is_left_out()
    {
        var lines = Eval("m.estimateLines({ estimate: { percent: 72, state: 'estimate', perHour: 2.5, minutes: 380, finishAt: '2026-11-29T18:40:00Z', lowMinutes: 240, highMinutes: 540, left: 16, waitingForYou: 12, heldByPool: 0, budget: { used: 804, max: 2000, perHour: 40, minutesToLimit: 1800 } } })");
        if (lines is null) return;
        var l = lines.Value;
        Assert.Equal("72 %", l.GetProperty("percent").GetString());
        Assert.Matches(@"^about 6 h 20 min left, around \d\d:\d\d$", l.GetProperty("main").GetString());
        Assert.Equal("range 4 h 00 min to 9 h 00 min", l.GetProperty("range").GetString());
        Assert.Equal("plus 12 waiting for you, not in the estimate", l.GetProperty("excluded").GetString());
        Assert.Equal("Agent runs 804 of 2000 in 24 h; at 40 an hour the budget is reached in about 30 h 00 min", l.GetProperty("budget").GetString());
    }

    [Theory]
    [InlineData("not-enough-data", "not enough data yet")]
    [InlineData("all-done", "every planned task is merged")]
    [InlineData("nothing-left", "nothing left for the agent")]
    public void The_estimate_without_a_time_says_why(string state, string text)
    {
        var lines = Eval($"m.estimateLines({{ estimate: {{ percent: 10, state: '{state}', left: 0, waitingForYou: 0, heldByPool: 0, budget: {{ used: 1, max: null, perHour: 0, minutesToLimit: null }} }} }})");
        if (lines is null) return;
        Assert.Equal(text, lines.Value.GetProperty("main").GetString());
        Assert.Equal(JsonValueKind.Null, lines.Value.GetProperty("range").ValueKind);
        Assert.Equal("Agent runs 1 in 24 h, no daily limit", lines.Value.GetProperty("budget").GetString());
    }

    [Theory]
    [InlineData("implementer", 0, "Build")]
    [InlineData("triage", 0, "Triage")]
    [InlineData("reviewer round 2", 1, "Review 2")]
    [InlineData("gate", 2, "Gate")]
    [InlineData("waiting to merge", 3, "Waiting to merge")]
    [InlineData("merging", 3, "Merge")]
    public void Each_running_slot_has_its_own_small_stepper(string stage, int at, string label)
    {
        var steps = Eval($"m.slotSteps('{stage}')");
        if (steps is null) return;
        Assert.Equal(at, steps.Value.GetProperty("at").GetInt32());
        Assert.Equal(label, steps.Value.GetProperty("label").GetString());
        Assert.Equal(4, steps.Value.GetProperty("dots").GetArrayLength());
    }

    [Theory]
    [InlineData("research", 0, "Research")]
    [InlineData("research, adding proposals", 1, "Proposals")]
    public void A_research_slot_has_its_own_steps(string stage, int at, string label)
    {
        // The Pool page showed a research task as the first of the four implementation steps, "Working", until it vanished.
        var steps = Eval($"m.slotSteps('{stage}')");
        if (steps is null) return;
        Assert.Equal(at, steps.Value.GetProperty("at").GetInt32());
        Assert.Equal(label, steps.Value.GetProperty("label").GetString());
        Assert.Equal(["Research", "Proposals", "Report"], steps.Value.GetProperty("steps").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal(3, steps.Value.GetProperty("dots").GetArrayLength());
    }

    [Theory]
    [InlineData("report", "Report ready", 3)]
    [InlineData("merged", "Merged", 4)]
    public void A_task_that_just_finished_shows_every_step_done_and_how_it_ended(string outcome, string label, int dots)
    {
        var steps = Eval($"m.finishedSteps('{outcome}')");
        if (steps is null) return;
        Assert.Equal(label, steps.Value.GetProperty("label").GetString());
        Assert.Equal(Enumerable.Repeat("ok", dots), steps.Value.GetProperty("dots").EnumerateArray().Select(d => d.GetString()));
    }

    [Fact]
    public void A_queue_row_says_in_plain_words_what_it_waits_for()
    {
        var status = "{ waiting: [{ id: '7', group: 'otherTask', code: 'depends-on', waitsFor: '314', text: 'waits for #314' }, { id: '8', group: 'you', code: 'owner-only', waitsFor: null, text: 'parked: contracts' }] }";
        var seven = Eval($"m.waitOf({status}, '7')");
        if (seven is null) return;
        Assert.Equal("314", seven.Value.GetProperty("waitsFor").GetString());
        var tones = Eval($"[m.rowPill({{ id: '7', readiness: 'waits for 314' }}, null, m.waitOf({status}, '7')), m.rowPill({{ id: '8', readiness: 'parked' }}, null, m.waitOf({status}, '8'))].map(p => p.text + ':' + p.tone)");
        Assert.Equal(["waits for #314:idle", "parked: contracts:need"], tones!.Value.EnumerateArray().Select(t => t.GetString()));
    }

    [Fact]
    public void The_page_is_built_from_the_shared_base_parts()
    {
        var js = Js("pool.js");
        Assert.Contains("liveIndicator(", js);
        Assert.Contains("poolBanner()", js);
        Assert.Contains("statusDot(", js);
        Assert.Contains("'pool-tiles'", js);
        Assert.Contains("'Running now'", js);
        Assert.Contains("'Settings in effect'", js);
        Assert.Contains("'Pause')", js);
        Assert.Contains("estimateLines(status", js);
        Assert.Contains("slotSteps(", js);
        // Kept from earlier work: Resume and run, the timed pause, put-back, moving tasks, adding tasks.
        Assert.Contains("runPoolButton(", js);
        Assert.Contains("putBack(key, row.id", js);
        Assert.Contains("/move`", js);
        Assert.Contains("'Add tasks'", js);
        Assert.Contains("resumeNow()", js);
        // Old big parts of the page are gone: no "Working now" list, no stats card of its own.
        Assert.DoesNotContain("'Working now'", js);
    }

    [Fact]
    public void The_layout_uses_the_design_sizes_and_works_on_a_phone()
    {
        var css = WwwrootFiles.Read("app.css");
        Assert.Contains(".pool-dash .tiles { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr));", css);
        Assert.Contains(".pool-cols { display: grid; grid-template-columns: minmax(0, 1.6fr) minmax(0, 1fr);", css);
        Assert.Contains(".pool-slot { display: grid; grid-template-columns: 54px minmax(0, 1fr) 150px 56px 24px;", css); // the last column is the row's ⋯ (#858)
        Assert.Contains("@media (max-width: 640px) { .pool-dash .tiles { grid-template-columns: repeat(2, minmax(0, 1fr));", css);
    }
}
