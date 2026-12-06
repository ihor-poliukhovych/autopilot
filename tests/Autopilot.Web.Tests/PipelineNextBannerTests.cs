using System.Text.Json;
using Xunit;

namespace Autopilot.Web.Tests;

/// <summary>Task 605, slice 1: the Pipeline tab says a never-triaged task is not triaged and offers "Triage this task".</summary>
public sealed class PipelineNextBannerTests
{
    private const string Setup = """
        const { detailPanel } = await import('./pipeline.js');
        const card = () => ({ detail: { meta: [], result: '-', note: '-' }, stages: [{ step: 'Qualify', state: 'pending', subSteps: [] }, { step: 'Implement', state: 'pending', subSteps: [] }], dots: [], outsideAutopilot: false });
        const panel = (item, jobs = []) => detailPanel('k', item, card(), { tab: 'progress' }, () => {}, jobs, async () => {}, null, null, { from: 'pipeline' });
        const info = p => ({
          banner: find(p, e => e.attrs['data-part'] === 'next-banner').map(e => text(e)),
          buttons: find(p, e => e.attrs['data-action'] === 'triage-this').map(text),
          reasons: find(p, e => e.attrs['data-part'] === 'stage-reason').map(text),
        });
        """;

    [Fact]
    public void A_task_never_triaged_shows_the_banner_with_Triage_this_task_and_the_first_step_waits_for_triage()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            console.log(JSON.stringify(info(panel({ id: 1, title: 'One', lastRun: { id: 'r' }, triage: null }))));
            """);
        if (r is not { } v) return;
        Assert.Contains("not been triaged", v.GetProperty("banner")[0].GetString());
        Assert.Equal(["Triage this task"], v.GetProperty("buttons").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["Waiting for triage"], v.GetProperty("reasons").EnumerateArray().Select(x => x.GetString()));
    }

    private const string AgentInfo = """
        const agent = (p) => ({
          banner: find(p, e => e.attrs['data-part'] === 'next-banner').map(e => text(e)),
          implement: find(p, e => e.attrs['data-action'] === 'implement-now').map(e => ({ text: text(e), disabled: !!(e.disabled || e.attrs.disabled), title: e.attrs.title || '' })),
          pool: find(p, e => e.attrs['data-action'] === 'add-to-pool').map(text),
          triage: find(p, e => e.attrs['data-action'] === 'triage-this').map(text),
          reasons: find(p, e => e.attrs['data-part'] === 'stage-reason').map(text),
        });
        const ready = { id: 1, title: 'One', lastRun: { id: 'r' }, triage: { label: 'agent-ready' } };
        """;

    [Fact]
    public void A_triaged_task_shows_no_not_triaged_banner()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            console.log(JSON.stringify(info(panel({ id: 1, title: 'One', lastRun: { id: 'r' }, triage: { verdict: 'agent-ready' } }))));
            """);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("banner").GetArrayLength());
        Assert.Equal(0, v.GetProperty("reasons").GetArrayLength());
    }

    [Fact]
    public void An_agent_ready_task_outside_the_pool_offers_Implement_now_and_Add_to_the_pool()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + AgentInfo + """
            console.log(JSON.stringify(agent(panel(ready))));
            """);
        if (r is not { } v) return;
        Assert.Contains("ready for an agent", v.GetProperty("banner")[0].GetString());
        var implement = Assert.Single(v.GetProperty("implement").EnumerateArray());
        Assert.Equal("Implement now", implement.GetProperty("text").GetString());
        Assert.False(implement.GetProperty("disabled").GetBoolean());
        Assert.Equal(["Add to the pool"], v.GetProperty("pool").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("triage").GetArrayLength());
        Assert.Equal(["Not in the pool"], v.GetProperty("reasons").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void A_last_run_that_did_not_publish_is_named_in_the_banner_and_ready_stays_for_a_task_with_no_run()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + AgentInfo + """
            const withStatus = (text, tone) => detailPanel('k', ready, { ...card(), status: { text, tone } }, { tab: 'progress' }, () => {}, [], async () => {}, null, null, { from: 'pipeline' });
            console.log(JSON.stringify({
              parked: agent(withStatus('Parked: waits for #515', 'idle')),
              rejected: agent(withStatus('Rejected by the gate: diff too large', 'bad')),
              failed: agent(withStatus('Failed at slice 1: test command', 'bad')),
              none: agent(panel(ready)),
              draft: agent(withStatus('Draft waits for you', 'wait')),
            }));
            """);
        if (r is not { } v) return;
        string Banner(string k) => v.GetProperty(k).GetProperty("banner")[0].GetString()!;
        foreach (var k in new[] { "parked", "rejected", "failed" })
            Assert.DoesNotContain("ready for an agent", Banner(k));
        Assert.StartsWith("Parked: waits for #515", Banner("parked"));
        Assert.StartsWith("Rejected by the gate", Banner("rejected"));
        Assert.StartsWith("Failed at slice 1", Banner("failed"));
        Assert.Equal("Retry", v.GetProperty("failed").GetProperty("implement")[0].GetProperty("text").GetString());
        Assert.Contains("ready for an agent", Banner("none"));
        Assert.Equal("Implement now", v.GetProperty("none").GetProperty("implement")[0].GetProperty("text").GetString());
        Assert.Contains("ready for an agent", Banner("draft"));
    }

    [Fact]
    public void Implement_now_is_disabled_with_a_reason_while_another_job_runs_on_the_task()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + AgentInfo + """
            const jobs = [{ job: { id: 'j1', workItemId: '1', kind: 'triage', isActive: true, status: 'running' } }];
            console.log(JSON.stringify(agent(panel(ready, jobs))));
            """);
        if (r is not { } v) return;
        var implement = Assert.Single(v.GetProperty("implement").EnumerateArray());
        Assert.True(implement.GetProperty("disabled").GetBoolean());
        Assert.Contains("job is running", implement.GetProperty("title").GetString());
    }

    [Fact]
    public void A_task_with_an_implement_job_running_shows_no_start_button()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + AgentInfo + """
            const jobs = [{ job: { id: 'j1', workItemId: '1', kind: 'implement', isActive: true, status: 'running' } }];
            console.log(JSON.stringify(agent(panel(ready, jobs))));
            """);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("implement").GetArrayLength());
        Assert.Equal(0, v.GetProperty("pool").GetArrayLength());
    }

    private const string StateInfo = """
        const state = (item, jobs = [], opts = {}) => {
          const p = detailPanel('k', item, card(), { tab: 'progress' }, () => {}, jobs, async () => {}, null, null, { from: 'pipeline', ...opts });
          return {
            banner: find(p, e => e.attrs['data-part'] === 'next-banner').map(e => text(e)),
            kind: find(p, e => e.attrs['data-part'] === 'next-banner').map(e => e.attrs['data-state']),
            runPool: find(p, e => e.attrs['data-action'] === 'run-pool').map(e => ({ text: text(e), href: e.attrs.href })),
            edit: find(p, e => e.attrs['data-action'] === 'edit-task' && find(p, b => b.attrs['data-part'] === 'next-banner').some(b => find(b, x => x === e).length)).map(e => e.attrs.title),
            starts: find(p, e => ['implement-now', 'add-to-pool', 'triage-this'].includes(e.attrs['data-action'])).length,
            reasons: find(p, e => e.attrs['data-part'] === 'stage-reason').map(text),
          };
        };
        """;

    [Fact]
    public void A_task_in_the_pool_while_the_pool_is_stopped_links_Run_pool_to_the_confirm_dialog()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + StateInfo + """
            const item = { id: 1, title: 'One', lastRun: { id: 'r' }, triage: { label: 'agent-ready' }, inPool: true };
            console.log(JSON.stringify({ stopped: state(item, [], { pool: 'stopped' }), paused: state(item, [], { pool: 'paused' }), running: state(item, [], { pool: 'running' }) }));
            """);
        if (r is not { } v) return;
        var stopped = v.GetProperty("stopped");
        Assert.Contains("The pool is stopped. Run pool", stopped.GetProperty("banner")[0].GetString());
        var link = Assert.Single(stopped.GetProperty("runPool").EnumerateArray());
        Assert.Equal("Run pool", link.GetProperty("text").GetString());
        Assert.Equal("#/p/k/pool/run", link.GetProperty("href").GetString());
        Assert.Equal(["The pool is stopped"], stopped.GetProperty("reasons").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("The pool is paused. Run pool", v.GetProperty("paused").GetProperty("banner")[0].GetString());
        Assert.Equal(0, v.GetProperty("running").GetProperty("banner").GetArrayLength());
    }

    [Fact]
    public void A_needs_human_task_says_what_is_missing_and_has_no_Edit_among_the_run_actions()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + StateInfo + """
            console.log(JSON.stringify(state({ id: 1, title: 'One', lastRun: { id: 'r' }, triage: { label: 'needs-human', reason: 'which database to use' } })));
            """);
        if (r is not { } v) return;
        Assert.Contains("Missing: which database to use", v.GetProperty("banner")[0].GetString());
        Assert.Equal(0, v.GetProperty("edit").GetArrayLength()); // D-087 rule 4: the pencil sits next to the title, not in the bar
        Assert.Equal(0, v.GetProperty("starts").GetInt32());
    }

    [Fact]
    public void A_running_task_shows_the_step_and_since_when_and_no_start_button()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + StateInfo + """
            const ready = { id: 1, title: 'One', lastRun: { id: 'r' }, triage: { label: 'agent-ready' } };
            const job = [{ job: { id: 'j1', workItemId: '1', kind: 'implement', isActive: true, status: 'running', step: 'Review 1', stepStartedAt: '2026-11-30T10:05:00Z' } }];
            console.log(JSON.stringify({ job: state(ready, job), slot: state({ ...ready, inPool: true }, [], { pool: 'stopped', running: { stage: 'Gate', since: '2026-11-30T10:05:00Z', pool: true } }) }));
            """);
        if (r is not { } v) return;
        foreach (var name in new[] { "job", "slot" })
        {
            var s = v.GetProperty(name);
            Assert.Equal(["running"], s.GetProperty("kind").EnumerateArray().Select(x => x.GetString()));
            Assert.Contains("since", s.GetProperty("banner")[0].GetString());
            Assert.Equal(0, s.GetProperty("starts").GetInt32());
            Assert.Equal(0, s.GetProperty("runPool").GetArrayLength());
        }
        Assert.Contains("Review 1", v.GetProperty("job").GetProperty("banner")[0].GetString());
        Assert.Contains("Gate", v.GetProperty("slot").GetProperty("banner")[0].GetString());
    }

    [Fact]
    public void The_banner_styles_use_tokens_only_and_stack_at_phone_width()
    {
        var lines = WwwrootFiles.Read("app.css").Split('\n').Where(l => l.Contains(".next-banner", StringComparison.Ordinal) || l.TrimStart().StartsWith(".stage-reason", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(lines);
        foreach (var l in lines.Where(l => !l.Contains("@media", StringComparison.Ordinal)))
            Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b|rgba?\(", l);
        Assert.Contains(lines, l => l.Contains("@media (max-width: 640px)", StringComparison.Ordinal) && l.Contains(".next-acts", StringComparison.Ordinal));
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
    public void The_Implement_now_button_calls_POST_start_for_the_task_and_Add_to_the_pool_posts_the_pool()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + AgentInfo + """
            const api = await import('./api.js');
            globalThis.window = globalThis;
            const p = panel({ ...ready, id: 7 });
            const click = async action => {
              const b = find(p, e => e.attrs['data-action'] === action)[0];
              b.listeners.click({ currentTarget: b });
              await new Promise(r => setTimeout(r, 300));
            };
            await click('implement-now');
            await click('add-to-pool');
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
    public void The_task_panel_path_shows_Running_now_and_disables_Implement_now_for_the_jobs_it_reads()
    {
        // The panel gets the jobs of /runs ({ job }) and the running map of runningOf: the same inputs renderTaskPanel builds.
        var r = PipelineLiveStepsTests.RunNode(Setup + AgentInfo + """
            const { runningOf } = await import('./pipeline.js');
            const runs = { jobs: [{ job: { id: 'j1', workItemId: 1, kind: 'implement', isActive: true, status: 'running', step: 'Gate', startedAt: '2026-11-30T10:05:00Z' } }] };
            const running = runningOf({ items: [ready], poolRunning: {} }, runs.jobs).get('1') || null;
            const p = detailPanel('k', ready, card(), { tab: 'progress' }, () => {}, runs.jobs, async () => {}, null, null, { from: 'tasks', pool: 'running', running });
            const triageRuns = [{ job: { id: 'j2', workItemId: 1, kind: 'triage', isActive: true, status: 'running' } }];
            const q = detailPanel('k', ready, card(), { tab: 'progress' }, () => {}, triageRuns, async () => {}, null, null, { from: 'tasks', pool: 'running', running: runningOf({}, triageRuns).get('1') || null });
            console.log(JSON.stringify({ implementing: agent(p), triaging: agent(q) }));
            """);
        if (r is not { } v) return;
        var a = v.GetProperty("implementing");
        Assert.Contains("Running now", a.GetProperty("banner")[0].GetString());
        Assert.Equal(0, a.GetProperty("implement").GetArrayLength());
        var t = Assert.Single(v.GetProperty("triaging").GetProperty("implement").EnumerateArray());
        Assert.True(t.GetProperty("disabled").GetBoolean());
    }

    [Fact]
    public void The_pool_run_address_opens_the_confirm_dialog_of_pool_js_and_the_banner_links_to_it()
    {
        var js = WwwrootFiles.Read("js/pool.js");
        Assert.Contains("rest[0] === 'run'", js, StringComparison.Ordinal);
        Assert.Contains("runPool(run.resume)", js, StringComparison.Ordinal);
        Assert.Contains("title: 'Run this pool?'", js, StringComparison.Ordinal);
        Assert.Contains("link(key, 'pool/run')", WwwrootFiles.Read("js/pipeline.js"), StringComparison.Ordinal);
    }

    [Fact]
    public void An_agent_ready_task_already_in_the_pool_offers_no_Implement_now()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + AgentInfo + """
            console.log(JSON.stringify(agent(panel({ ...ready, inPool: true }))));
            """);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("implement").GetArrayLength());
    }
}
