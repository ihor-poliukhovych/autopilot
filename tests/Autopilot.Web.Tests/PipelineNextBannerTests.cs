using System.Text.Json;
using Xunit;

namespace Autopilot.Web.Tests;

/// <summary>
/// Task 605 and 785: what the Pipeline tab says is next. The old banner (task 605) is the next-step bar since task 785 (D-087);
/// the cases keep their intent and read the bar. The bar itself is covered by <see cref="NextBarTests"/>.
/// </summary>
public sealed class PipelineNextBannerTests
{
    private const string Setup = """
        const { detailPanel } = await import('./pipeline.js');
        const card = () => ({ detail: { meta: [], result: '-', note: '-' }, stages: [{ step: 'Qualify', state: 'pending', subSteps: [] }, { step: 'Implement', state: 'pending', subSteps: [] }], dots: [], outsideAutopilot: false });
        const panel = (item, jobs = [], opts = {}, status = null) => detailPanel('k', item, { ...card(), status }, { tab: 'progress' }, () => {}, jobs, async () => {}, null, null, { from: 'pipeline', ...opts });
        const one = (p, part) => find(p, e => e.attrs['data-part'] === part)[0] || null;
        const info = p => {
          const bar = one(p, 'next-bar');
          const menu = one(bar, 'next-menu');
          const inMenu = new Set(menu ? find(menu, () => true) : []);
          const btn = e => ({ text: text(e), cls: [...e.set].join(' '), disabled: !!(e.disabled || e.attrs.disabled), title: e.attrs.title || '', href: e.attrs.href || null });
          return {
            bars: find(p, e => e.attrs['data-part'] === 'next-bar').length,
            state: bar.attrs['data-state'],
            sentence: text(one(bar, 'next-sentence')),
            line: one(bar, 'next-line') ? text(one(bar, 'next-line')) : '',
            visible: find(bar, e => has(e, 'bt') && !inMenu.has(e) && !has(e, 'i')).map(btn),
            reasons: find(p, e => e.attrs['data-part'] === 'stage-reason').map(text),
            old: find(p, e => ['triage-this', 'implement-now', 'add-to-pool', 'triage-again'].includes(e.attrs['data-action'])).length,
            oldBanner: find(p, e => e.attrs['data-part'] === 'next-banner').length,
          };
        };
        const ready = { id: 1, title: 'One', lastRun: { id: 'r' }, triage: { label: 'agent-ready' } };
        """;

    [Fact]
    public void A_task_never_triaged_shows_the_bar_with_Triage_and_the_first_step_waits_for_triage()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            console.log(JSON.stringify(info(panel({ id: 1, title: 'One', lastRun: { id: 'r' }, triage: null }))));
            """);
        if (r is not { } v) return;
        Assert.Equal(1, v.GetProperty("bars").GetInt32());
        Assert.Equal("Not triaged yet", v.GetProperty("sentence").GetString());
        Assert.Equal(["Triage"], v.GetProperty("visible").EnumerateArray().Select(x => x.GetProperty("text").GetString()));
        Assert.Equal(["Waiting for triage"], v.GetProperty("reasons").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("old").GetInt32());
        Assert.Equal(0, v.GetProperty("oldBanner").GetInt32());
    }

    [Fact]
    public void A_triaged_task_shows_no_not_triaged_sentence()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            console.log(JSON.stringify(info(panel({ id: 1, title: 'One', lastRun: { id: 'r' }, triage: { label: 'agent-ready' } }))));
            """);
        if (r is not { } v) return;
        Assert.DoesNotContain("Not triaged", v.GetProperty("sentence").GetString());
        Assert.DoesNotContain("Waiting for triage", v.GetProperty("reasons").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void An_agent_ready_task_outside_the_pool_offers_Start_and_Queue()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            console.log(JSON.stringify(info(panel(ready))));
            """);
        if (r is not { } v) return;
        Assert.Equal("Ready for an agent", v.GetProperty("sentence").GetString());
        var visible = v.GetProperty("visible").EnumerateArray().ToList();
        Assert.Equal(["Start", "Queue"], visible.Select(x => x.GetProperty("text").GetString()));
        Assert.False(visible[0].GetProperty("disabled").GetBoolean());
        Assert.Equal(["Not in the pool"], v.GetProperty("reasons").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void A_last_run_that_did_not_publish_is_named_in_the_bar_and_ready_stays_for_a_task_with_no_run()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const withStatus = (text, tone) => info(panel(ready, [], {}, { text, tone }));
            console.log(JSON.stringify({
              parked: withStatus('Parked: waits for #515', 'idle'),
              rejected: withStatus('Rejected by the gate: diff too large', 'bad'),
              none: info(panel(ready)),
              draft: withStatus('Draft waits for you', 'wait'),
            }));
            """);
        if (r is not { } v) return;
        string Line(string k) => v.GetProperty(k).GetProperty("line").GetString()!;
        foreach (var k in new[] { "parked", "rejected" })
            Assert.StartsWith(k == "parked" ? "Parked: waits for #515" : "Rejected by the gate", Line(k));
        Assert.Equal("Start", v.GetProperty("rejected").GetProperty("visible")[0].GetProperty("text").GetString());
        Assert.DoesNotContain("Parked", v.GetProperty("none").GetProperty("line").GetString());
        Assert.Equal("Ready for an agent", v.GetProperty("none").GetProperty("sentence").GetString());
        Assert.Equal("Ready for an agent", v.GetProperty("draft").GetProperty("sentence").GetString());
    }

    [Fact]
    public void Start_is_disabled_with_a_reason_while_another_job_runs_on_the_task()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const jobs = [{ job: { id: 'j1', workItemId: '1', kind: 'triage', isActive: true, status: 'running' } }];
            console.log(JSON.stringify(info(panel(ready, jobs))));
            """);
        if (r is not { } v) return;
        var start = v.GetProperty("visible")[0];
        Assert.Equal("Start", start.GetProperty("text").GetString());
        Assert.True(start.GetProperty("disabled").GetBoolean());
        Assert.Contains("job is running", start.GetProperty("title").GetString());
    }

    [Fact]
    public void A_task_with_an_implement_job_running_shows_only_Stop()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const jobs = [{ job: { id: 'j1', workItemId: '1', kind: 'implement', isActive: true, status: 'running' } }];
            console.log(JSON.stringify(info(panel(ready, jobs))));
            """);
        if (r is not { } v) return;
        Assert.Equal(["Stop"], v.GetProperty("visible").EnumerateArray().Select(x => x.GetProperty("text").GetString()));
        Assert.Equal(0, v.GetProperty("old").GetInt32());
    }

    [Fact]
    public void A_task_in_the_pool_while_the_pool_is_stopped_links_Run_pool_to_the_confirm_dialog()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const item = { ...ready, inPool: true };
            console.log(JSON.stringify({ stopped: info(panel(item, [], { pool: 'stopped' })), paused: info(panel(item, [], { pool: 'paused' })), running: info(panel(item, [], { pool: 'running' })) }));
            """);
        if (r is not { } v) return;
        var stopped = v.GetProperty("stopped");
        Assert.Equal("Queued, the pool is stopped", stopped.GetProperty("sentence").GetString());
        var link = Assert.Single(stopped.GetProperty("visible").EnumerateArray());
        Assert.Equal("Run pool", link.GetProperty("text").GetString());
        Assert.Equal("#/p/k/pool/run", link.GetProperty("href").GetString());
        Assert.Equal(["The pool is stopped"], stopped.GetProperty("reasons").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("Queued, the pool is paused", v.GetProperty("paused").GetProperty("sentence").GetString());
        Assert.DoesNotContain("Run pool", v.GetProperty("running").GetProperty("visible").EnumerateArray().Select(x => x.GetProperty("text").GetString()));
    }

    [Fact]
    public void A_needs_human_task_says_what_is_missing_and_has_no_button_in_the_bar()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            console.log(JSON.stringify(info(panel({ id: 1, title: 'One', lastRun: { id: 'r' }, triage: { label: 'needs-human', reason: 'which database to use' } }))));
            """);
        if (r is not { } v) return;
        Assert.Contains("Missing: which database to use", v.GetProperty("line").GetString());
        Assert.Equal(0, v.GetProperty("visible").GetArrayLength());
    }

    [Fact]
    public void A_running_task_shows_the_step_and_since_when_and_no_start_button()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const job = [{ job: { id: 'j1', workItemId: '1', kind: 'implement', isActive: true, status: 'running', step: 'Review 1', stepStartedAt: '2026-11-30T10:05:00Z' } }];
            console.log(JSON.stringify({ job: info(panel(ready, job)), slot: info(panel({ ...ready, inPool: true }, [], { pool: 'stopped', running: { stage: 'Gate', since: '2026-11-30T10:05:00Z', pool: true } })) }));
            """);
        if (r is not { } v) return;
        foreach (var name in new[] { "job", "slot" })
        {
            var s = v.GetProperty(name);
            Assert.Equal("running", s.GetProperty("state").GetString());
            Assert.Contains("since", s.GetProperty("line").GetString());
            Assert.Equal(["Stop"], s.GetProperty("visible").EnumerateArray().Select(x => x.GetProperty("text").GetString()));
        }
        Assert.Contains("Review 1", v.GetProperty("job").GetProperty("sentence").GetString());
        Assert.Contains("Gate", v.GetProperty("slot").GetProperty("sentence").GetString());
    }

    [Fact]
    public void The_bar_styles_use_tokens_only_and_stack_at_phone_width()
    {
        var lines = WwwrootFiles.Read("app.css").Split('\n').Where(l => l.Contains(".nb ", StringComparison.Ordinal) || l.Contains(".nb.", StringComparison.Ordinal) || l.TrimStart().StartsWith(".stage-reason", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(lines);
        foreach (var l in lines.Where(l => !l.Contains("@media", StringComparison.Ordinal)))
            Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b|rgba?\(", l);
        Assert.Contains(lines, l => l.Contains("@media (max-width: 640px)", StringComparison.Ordinal) && l.Contains(".nb .acts", StringComparison.Ordinal));
    }

    private const string RecordingApi = """
        export const calls = [];
        export const get = async url => { calls.push({ get: url }); return {}; };
        export const post = async (url, body) => { calls.push({ url, body }); return {}; };
        export const put = async () => ({});
        export const del = async () => ({});
        export const upload = async () => ({});
        export const api = async () => ({});
        export class ApiError extends Error {}
        """;

    [Fact]
    public void The_Start_button_calls_POST_start_for_the_task_and_Queue_posts_the_pool()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const api = await import('./api.js');
            globalThis.window = globalThis;
            const p = panel({ ...ready, id: 7 });
            const click = async part => {
              const b = one(p, part);
              b.listeners.click({ currentTarget: b });
              await new Promise(r => setTimeout(r, 300));
            };
            await click('next-primary');
            await click('next-second');
            console.log(JSON.stringify(api.calls.filter(c => c.url).map(c => c.url)));
            """, RecordingApi);
        if (r is not { } v) return;
        Assert.Equal(["/projects/k/tasks/7/start", "/projects/k/pool"], v.EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void The_task_panel_reads_the_jobs_and_the_pool_state_on_every_reload_and_passes_them_to_the_panel()
    {
        var js = WwwrootFiles.Read("js/tasks.js");
        var start = js.IndexOf("async function renderTaskPanel", StringComparison.Ordinal);
        Assert.True(start > 0);
        var body = js[start..js.IndexOf("function triageNotes", start, StringComparison.Ordinal)];
        Assert.Contains("/runs`", body, StringComparison.Ordinal);
        Assert.Contains("const reload = async () => { await refresh(); paint();", body, StringComparison.Ordinal);
        Assert.Contains("runningOf(sel.data, jobs)", body, StringComparison.Ordinal);
        Assert.Contains("state, paint, jobs, reload", body, StringComparison.Ordinal);
        Assert.DoesNotContain("paint, [], reload", body, StringComparison.Ordinal);
    }

    [Fact]
    public void The_task_panel_path_shows_Running_and_disables_Start_for_the_jobs_it_reads()
    {
        // The panel gets the jobs of /runs ({ job }) and the running map of runningOf: the same inputs renderTaskPanel builds.
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const { runningOf } = await import('./pipeline.js');
            const runs = { jobs: [{ job: { id: 'j1', workItemId: 1, kind: 'implement', isActive: true, status: 'running', step: 'Gate', startedAt: '2026-11-30T10:05:00Z' } }] };
            const running = runningOf({ items: [ready], poolRunning: {} }, runs.jobs).get('1') || null;
            const p = panel(ready, runs.jobs, { from: 'tasks', pool: 'running', running });
            const triageRuns = [{ job: { id: 'j2', workItemId: 1, kind: 'triage', isActive: true, status: 'running' } }];
            const q = panel(ready, triageRuns, { from: 'tasks', pool: 'running', running: runningOf({}, triageRuns).get('1') || null });
            console.log(JSON.stringify({ implementing: info(p), triaging: info(q) }));
            """);
        if (r is not { } v) return;
        var a = v.GetProperty("implementing");
        Assert.Contains("Running", a.GetProperty("sentence").GetString());
        Assert.Equal(["Stop"], a.GetProperty("visible").EnumerateArray().Select(x => x.GetProperty("text").GetString()));
        Assert.True(v.GetProperty("triaging").GetProperty("visible")[0].GetProperty("disabled").GetBoolean());
    }

    [Fact]
    public void The_pool_run_address_opens_the_confirm_dialog_of_pool_js_and_the_bar_links_to_it()
    {
        var js = WwwrootFiles.Read("js/pool.js");
        Assert.Contains("rest[0] === 'run'", js, StringComparison.Ordinal);
        Assert.Contains("runPool(run.resume)", js, StringComparison.Ordinal);
        Assert.Contains("title: 'Run this pool?'", js, StringComparison.Ordinal);
        Assert.Contains("/pool/run", WwwrootFiles.Read("js/nextbar.js"), StringComparison.Ordinal);
    }

    [Fact]
    public void An_agent_ready_task_already_in_the_pool_offers_no_Start()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            console.log(JSON.stringify(info(panel({ ...ready, inPool: true }))));
            """);
        if (r is not { } v) return;
        Assert.DoesNotContain("Start", v.GetProperty("visible").EnumerateArray().Select(x => x.GetProperty("text").GetString()));
    }
}
