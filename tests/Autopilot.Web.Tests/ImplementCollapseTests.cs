using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>Task 621: the Implement steps are one line ("4 slices · attempt 2 · 18m 40s"), opened by click or Enter, and match the mockup.</summary>
public sealed class ImplementCollapseTests
{
    private static JsonElement? Run(string body) => PipelineLiveStepsTests.RunNode(body);

    private const string Setup = """
        const { detailPanel, implementSummary, isImplementOpen } = await import('./pipeline.js');
        const NOW = Date.parse('2026-12-02T12:00:00Z');
        const done = (name, seconds) => ({ name, state: 'done', seconds, time: Math.round(seconds / 60) + ' min' });
        // The three runs of the mockup: a finished run, a running third slice and a failed second slice.
        const finished = [done('Implementer 1', 190), done('Implementer 2', 362), done('Implementer 3 (attempt 2)', 331), done('Implementer 4', 237)];
        const running = [done('Implementer 1', 190), done('Implementer 2', 362),
          { name: 'Implementer 3 (slice 3 of 4: a very long slice title that must stay out of the line)', state: 'current', since: new Date(NOW - 113000).toISOString() }, { name: 'Gate', state: 'pending' }];
        const failed = [done('Implementer 1', 190), { name: 'Implementer 2 (attempt 2)', state: 'problem', seconds: 362 }, { name: 'Gate', state: 'pending' }];
        const panel = (subSteps, state, id = 7) => {
          const card = { detail: { meta: [], result: '-', note: '-' }, dots: [], stages: [{ step: 'Implement', state: 'pending', subSteps: [] }] };
          const steps = { live: true, log: [], cost: { total: 'n/a', rows: [] }, stages: [{ step: 'Implement', state, subSteps }] };
          return detailPanel('k', { id, title: 't' }, card, { tab: 'progress' }, () => {}, [], async () => {}, steps);
        };
        const sum = el => find(el, e => e.attrs['data-part'] === 'implement-summary')[0];
        const list = el => find(el, e => e.attrs['data-part'] === 'implement-steps')[0];

        """;

    private static readonly string Mockup = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "design", "pipeline-implement-collapse-mockup.html"));

    private static string[] MockupLines() =>
        Regex.Matches(Mockup, "<button class=\"sum\"[^>]*><span class=\"car\">[^<]*</span><span>([^<]+)</span>").Select(m => m.Groups[1].Value).Distinct().ToArray();

    [Fact]
    public void The_collapsed_line_matches_the_mockup_for_a_finished_run_a_running_step_and_a_failed_step()
    {
        var r = Run(Setup + """
            console.log(JSON.stringify({
              finished: implementSummary(finished, 'done', NOW), running: implementSummary(running, 'current', NOW), failed: implementSummary(failed, 'problem', NOW) }));
            """);
        if (r is not { } v) return;
        var lines = MockupLines();
        // The mockup's frames, in order of first appearance: finished, running, failed.
        Assert.Equal(3, lines.Length);
        Assert.Equal(lines[0], v.GetProperty("finished").GetProperty("text").GetString());
        Assert.Equal(lines[1], v.GetProperty("running").GetProperty("text").GetString());
        Assert.Equal(lines[2], v.GetProperty("failed").GetProperty("text").GetString());
        Assert.Equal("run", v.GetProperty("running").GetProperty("tone").GetString());
        Assert.Equal("bad", v.GetProperty("failed").GetProperty("tone").GetString());
    }

    [Fact]
    public void The_running_total_includes_the_time_of_the_running_step_so_far_and_the_title_is_not_in_the_line()
    {
        var r = Run(Setup + """
            console.log(JSON.stringify({ at: implementSummary(running, 'current', NOW).text, later: implementSummary(running, 'current', NOW + 60000).text }));
            """);
        if (r is not { } v) return;
        Assert.Equal("Slice 3 of 4 running · attempt 1 · 11m 05s", v.GetProperty("at").GetString());
        Assert.Equal("Slice 3 of 4 running · attempt 1 · 12m 05s", v.GetProperty("later").GetString());
        Assert.DoesNotContain("long slice title", v.GetProperty("at").GetString());
    }

    [Fact]
    public void The_panel_shows_the_collapsed_line_and_keeps_the_steps_in_a_hidden_list_with_the_title_in_it()
    {
        var r = Run(Setup + """
            const p = panel(running, 'current', 41);
            console.log(JSON.stringify({
              text: text(sum(p)), expanded: sum(p).attrs['aria-expanded'], hidden: list(p).attrs.hidden !== undefined,
              controls: sum(p).attrs['aria-controls'] === list(p).attrs.id, cls: sum(p).attrs.class,
              titleInList: text(list(p)).includes('a very long slice title'), titleInLine: text(sum(p)).includes('a very long slice title'),
              tooltip: sum(p).attrs.title.includes('a very long slice title'),
            }));
            """);
        if (r is not { } v) return;
        Assert.Contains("Slice 3 of 4 running", v.GetProperty("text").GetString());
        Assert.Equal("false", v.GetProperty("expanded").GetString());
        Assert.True(v.GetProperty("hidden").GetBoolean());
        Assert.True(v.GetProperty("controls").GetBoolean());
        Assert.Contains("run", v.GetProperty("cls").GetString());
        Assert.True(v.GetProperty("titleInList").GetBoolean());
        Assert.False(v.GetProperty("titleInLine").GetBoolean());
        Assert.True(v.GetProperty("tooltip").GetBoolean());
    }

    [Fact]
    public void A_failed_step_stays_recognisable_when_collapsed()
    {
        var r = Run(Setup + """
            const p = panel(failed, 'problem', 42);
            console.log(JSON.stringify({ text: text(sum(p)), cls: sum(p).attrs.class }));
            """);
        if (r is not { } v) return;
        Assert.Contains("Failed at slice 2", v.GetProperty("text").GetString());
        Assert.Contains("bad", v.GetProperty("cls").GetString());
    }

    [Fact]
    public void A_click_opens_the_steps_and_a_live_refresh_keeps_them_opened_then_a_second_click_collapses()
    {
        var r = Run(Setup + """
            const first = panel(running, 'current', 43);
            sum(first).listeners.click();
            // The live refresh draws the panel again with newer data: it stays opened.
            const refreshed = panel([...running.slice(0, 2), { ...running[2], since: new Date(NOW - 53000).toISOString() }], 'current', 43);
            const open = { expanded: sum(refreshed).attrs['aria-expanded'], hidden: list(refreshed).attrs.hidden !== undefined, stored: isImplementOpen(43) };
            sum(refreshed).listeners.click();
            const collapsed = panel(running, 'current', 43);
            const other = panel(running, 'current', 44);
            console.log(JSON.stringify({ open, after: { expanded: sum(collapsed).attrs['aria-expanded'], hidden: list(collapsed).attrs.hidden !== undefined }, other: sum(other).attrs['aria-expanded'] }));
            """);
        if (r is not { } v) return;
        Assert.Equal("true", v.GetProperty("open").GetProperty("expanded").GetString());
        Assert.False(v.GetProperty("open").GetProperty("hidden").GetBoolean());
        Assert.True(v.GetProperty("open").GetProperty("stored").GetBoolean());
        Assert.Equal("false", v.GetProperty("after").GetProperty("expanded").GetString());
        Assert.True(v.GetProperty("after").GetProperty("hidden").GetBoolean());
        Assert.Equal("false", v.GetProperty("other").GetString());
    }

    [Fact]
    public void The_toggle_is_a_real_button_so_Enter_and_Space_open_it()
    {
        var r = Run(Setup + "const p = panel(finished, 'done', 45); console.log(JSON.stringify({ tag: sum(p).tag, type: sum(p).attrs.type }));");
        if (r is not { } v) return;
        Assert.Equal("button", v.GetProperty("tag").GetString());
        Assert.Equal("button", v.GetProperty("type").GetString());
    }

    [Fact]
    public void A_stage_with_nothing_started_has_no_collapsed_line_and_other_stages_are_unchanged()
    {
        var r = Run(Setup + """
            const p = panel([{ name: 'Implementer 1', state: 'pending' }, { name: 'Gate', state: 'pending' }], 'pending', 46);
            console.log(JSON.stringify({ sum: !!sum(p), chips: find(p, e => e.tag === 'li' && has(e, 'sub')).length }));
            """);
        if (r is not { } v) return;
        Assert.False(v.GetProperty("sum").GetBoolean());
        Assert.Equal(2, v.GetProperty("chips").GetInt32());
    }

    // Owner, 2 Dec (task 198): Conflicts failed twice, Gate and Publish never ran, yet the page showed Implement green and Merge current.
    private const string Case198 = """
        const failed198 = [done('Implementer 1 (attempt 2)', 600), done('Pool master (attempt 2)', 60), done('Review 1 (attempt 2)', 120),
          { name: 'Conflicts (attempt 2)', state: 'problem', seconds: 1800, time: '30 min' }, { name: 'Gate', state: 'pending' }, { name: 'Publish', state: 'pending' }];
        const card198 = { detail: { meta: [], result: '-', note: '-' }, dots: ['Start', 'Qualify', 'Implement', 'Merge'].map((step, i) => ({ step, state: i < 3 ? 'done' : 'current' })),
          stages: [{ step: 'Implement', state: 'done', subSteps: [] }, { step: 'Merge', state: 'current', subSteps: [] }] };
        const steps198 = { live: true, log: [], cost: { total: 'n/a', rows: [] }, stages: [{ step: 'Implement', state: 'problem', subSteps: failed198 }, { step: 'Merge', state: 'pending', subSteps: [{ name: 'Waiting to merge', state: 'pending' }] }] };
        const item198 = { id: 198, title: 't', triage: { label: 'agent-ready' }, inPool: false };
        """;

    [Fact]
    public void A_failed_Conflicts_step_makes_Implement_red_and_current_Merge_pending_and_the_banner_agrees()
    {
        var r = Run(Setup + Case198 + """
            const p = detailPanel('k', item198, card198, { tab: 'progress' }, () => {}, [], async () => {}, steps198);
            const stage = n => find(p, e => e.tag === 'li' && e.attrs['data-stage'] === n)[0];
            const banner = find(p, e => e.attrs['data-part'] === 'next-banner')[0];
            console.log(JSON.stringify({
              implement: [...stage('Implement').set].join(' '), merge: [...stage('Merge').set].join(' '),
              line: text(sum(p)), banner: text(banner), state: banner.attrs['data-state'],
              drafts: find(p, e => text(e).includes('Review draft')).length,
            }));
            """);
        if (r is not { } v) return;
        Assert.Contains("problem", v.GetProperty("implement").GetString());
        Assert.DoesNotContain("done", v.GetProperty("implement").GetString());
        Assert.DoesNotContain("current", v.GetProperty("merge").GetString());
        Assert.Contains("Failed at Conflicts · attempt 2", v.GetProperty("line").GetString());
        Assert.Contains("The last attempt failed at Conflicts (2 attempts)", v.GetProperty("banner").GetString());
        Assert.Contains("It is not in the pool", v.GetProperty("banner").GetString());
        Assert.Equal(0, v.GetProperty("drafts").GetInt32());
    }

    [Fact]
    public void The_live_steps_make_Implement_the_problem_and_Merge_pending_when_Conflicts_failed_and_Gate_never_ran()
    {
        var runs = new[]
        {
            Run("implementer", 1, true), Run("reviewer", 1, true),
            Run("conflicts", 2, false),
        };
        var stages = PipelineLiveSteps.StagesOf(runs, null).ToDictionary(s => s.Step);
        Assert.Equal("problem", stages["Implement"].State);
        Assert.Equal("pending", stages["Merge"].State);
        Assert.Contains(stages["Implement"].SubSteps, c => c.Name.StartsWith("Conflicts", StringComparison.Ordinal) && c.State == "problem");

        // A step that failed and then passed is not a problem.
        var retried = PipelineLiveSteps.StagesOf([.. runs, Run("conflicts", 2, true)], null).ToDictionary(s => s.Step);
        Assert.Null(retried["Implement"].State);
        Assert.Null(retried["Merge"].State);
    }

    private static int _runId;

    private static Autopilot.Core.Runs.AgentRunRecord Run(string role, int minute, bool ok) =>
        new(++_runId, "198", "p", role, 1, 1, DateTimeOffset.Parse("2026-12-02T10:00:00Z").AddMinutes(minute), DateTimeOffset.Parse("2026-12-02T10:00:00Z").AddMinutes(minute + 1), ok,
            Autopilot.Core.TokenUsage.Zero, 0m, null, ok ? null : "merge conflicts");
}
