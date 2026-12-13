using System.Text.Json;
using Xunit;

namespace Autopilot.Web.Tests;

/// <summary>
/// Task 605, then task 853: what the panel says is next. The Pipeline banner of task 605 became the next-step bar
/// (nextbar.js), the same on every tab; these are its first cases, kept with the reason the stepper shows. Every state of
/// the mockup is in <see cref="TaskPanelNextBarTests"/>.
/// </summary>
public sealed class PipelineNextBannerTests
{
    private const string Setup = """
        const { detailPanel } = await import('./pipeline.js');
        const card = () => ({ detail: { meta: [], result: '-', note: '-' }, stages: [{ step: 'Triage', id: 'triage', state: 'pending', subSteps: [] }, { step: 'Build', id: 'build', state: 'pending', subSteps: [] }], dots: [], outsideAutopilot: false });
        const panel = (item, jobs = [], opts = {}, c = card()) => detailPanel('k', item, c, { tab: 'progress' }, () => {}, jobs, async () => {}, null, null, { from: 'pipeline', ...opts });
        const visible = (p, cls) => find(p, e => e.attrs['data-part'] === 'next-bar').flatMap(b => find(b, e => e.tag === 'button' && e.attrs.role !== 'menuitem' && cls(e)));
        const info = p => {
          const bar = find(p, e => e.attrs['data-part'] === 'next-bar')[0];
          return {
            state: bar.attrs['data-state'],
            say: text(find(bar, e => e.attrs['data-part'] === 'next-say')[0]),
            primary: visible(p, e => has(e, 'p')).map(text),
            second: visible(p, e => e.attrs.class === 'bt').map(text),
            actions: visible(p, () => true).map(e => e.attrs['data-action']),
            menu: find(bar, e => e.attrs.role === 'menuitem').map(e => e.attrs['data-action']),
            reasons: find(p, e => e.attrs['data-part'] === 'stage-reason').map(text),
          };
        };
        const ready = { id: 1, title: 'One', lastRun: { id: 'r' }, triage: { label: 'agent-ready' } };
        """;

    private static string[] Strings(JsonElement e) => e.EnumerateArray().Select(x => x.GetString()!).ToArray();

    [Theory]
    [InlineData("true", "Draft PR !57 waits for your review", "Draft PR ↗")]
    [InlineData("false", "PR !57 waits for your review", "PR ↗")]
    public void The_bar_says_Draft_PR_or_PR_as_publisher_draft_says(string draft, string say, string link)
    {
        var r = PipelineLiveStepsTests.RunNode($$"""
            const { barModel } = await import('./nextbar.js');
            const m = barModel({ item: { id: 1 }, draftPr: {{draft}}, prUrl: 'https://dev.azure.com/o/p/_git/r/pullrequest/57' }, 'draft');
            console.log(JSON.stringify({ say: m.say, link: m.links[0].label }));
            """);
        if (r is not { } v) return;
        Assert.Equal(say, v.GetProperty("say").GetString());
        Assert.Equal(link, v.GetProperty("link").GetString());
    }

    [Fact]
    public void A_task_never_triaged_shows_Triage_and_the_first_step_waits_for_triage()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            console.log(JSON.stringify(info(panel({ id: 1, title: 'One', lastRun: { id: 'r' }, triage: null }))));
            """);
        if (r is not { } v) return;
        Assert.Equal("not-triaged", v.GetProperty("state").GetString());
        Assert.Equal("Not triaged yet", v.GetProperty("say").GetString());
        Assert.Equal(["Triage"], Strings(v.GetProperty("primary")));
        Assert.Equal(["Waiting for triage"], Strings(v.GetProperty("reasons")));
    }

    [Fact]
    public void A_triaged_task_is_not_called_not_triaged()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            console.log(JSON.stringify(info(panel({ id: 1, title: 'One', lastRun: { id: 'r' }, triage: { verdict: 'agent-ready' } }))));
            """);
        if (r is not { } v) return;
        Assert.NotEqual("not-triaged", v.GetProperty("state").GetString());
        Assert.Equal(0, v.GetProperty("reasons").GetArrayLength());
    }

    [Fact]
    public void An_agent_ready_task_outside_the_pool_has_Add_to_the_pool_blue_and_Implement_now_outlined()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + "console.log(JSON.stringify(info(panel(ready))));");
        if (r is not { } v) return;
        Assert.Equal("Ready for an agent · not in the pool", v.GetProperty("say").GetString());
        Assert.Equal(["Add to the pool"], Strings(v.GetProperty("primary")));
        Assert.Equal(["Implement now"], Strings(v.GetProperty("second")));
        Assert.Equal(["Not in the pool"], Strings(v.GetProperty("reasons")));
    }

    [Fact]
    public void A_last_run_that_did_not_publish_is_named_and_ready_stays_for_a_task_with_no_bad_run()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const withStatus = text => info(panel(ready, [], {}, { ...card(), status: { text } }));
            console.log(JSON.stringify({
              parked: withStatus('Parked: waits for #515'),
              rejected: withStatus('Rejected by the gate: diff too large'),
              failed: withStatus('Failed at slice 1: test command'),
              none: info(panel(ready)),
              draft: withStatus('Draft waits for you'),
            }));
            """);
        if (r is not { } v) return;
        string Say(string k) => v.GetProperty(k).GetProperty("say").GetString()!;
        Assert.Equal("Parked: waits for #515", Say("parked"));
        Assert.Equal(["Retry"], Strings(v.GetProperty("parked").GetProperty("primary")));
        Assert.Equal("Failed: the gate rejected the run", Say("rejected"));
        Assert.Equal("Failed at slice 1", Say("failed"));
        Assert.Equal(["Retry"], Strings(v.GetProperty("failed").GetProperty("primary")));
        Assert.Equal("Ready for an agent · not in the pool", Say("none"));
        Assert.Equal("Ready for an agent · not in the pool", Say("draft"));
    }

    [Fact]
    public void A_failure_is_said_under_the_step_that_failed_and_its_line_has_no_stray_punctuation()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const chip = (name, state) => ({ name, state });
            const stage = (id, step, state, subSteps) => ({ id, step, state, subSteps });
            const stages = [stage('build', 'Build', 'problem', [chip('Red test', 'done'), chip('Green test', 'problem'), chip('Review', 'pending')]),
              stage('approve', 'Gate', 'pending', [chip('Builds', 'pending')]), stage('merge', 'Merge', 'pending', [chip('Merged', 'pending')])];
            const c = { ...card(), stages, status: { text: 'Rejected by the harness: The merge gate rejected the change (1 finding(s)):' } };
            const p = detailPanel('k', ready, c, { tab: 'progress' }, () => {}, [], async () => {}, { stages }, null, { from: 'pipeline' });
            const under = find(p, e => e.attrs['data-stage']).filter(s => find(s, e => e.attrs['data-part'] === 'stage-reason').length).map(s => s.attrs['data-stage']);
            const bar = find(p, e => e.attrs['data-part'] === 'next-bar')[0];
            console.log(JSON.stringify({ under, say: text(find(bar, e => e.attrs['data-part'] === 'next-say')[0]), line: text(find(bar, e => e.attrs['data-part'] === 'next-line')[0] || bar) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["Build"], Strings(v.GetProperty("under")));
        Assert.Equal("Failed at green test", v.GetProperty("say").GetString());
        Assert.DoesNotContain(":.", v.GetProperty("line").GetString());
    }

    [Fact]
    public void A_finished_job_that_ended_before_the_last_run_began_is_not_shown_with_that_run()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { runJobs } = await import('./pipeline.js');
            const job = (id, finishedAt, extra = {}) => ({ job: { id, workItemId: 5, isActive: false, status: 'succeeded', kind: 'triage', startedAt: '2026-12-13T08:00:00Z', finishedAt, ...extra } });
            const item = { id: 5, lastRun: { startedAt: '2026-12-13T09:00:00Z' } };
            const ids = list => list.map(e => e.job.id);
            console.log(JSON.stringify({
              older: ids(runJobs([job('triage', '2026-12-13T08:05:00Z'), job('implement', '2026-12-13T09:30:00Z', { kind: 'implement' }), job('live', null, { isActive: true })], item)),
              noRun: ids(runJobs([job('triage', '2026-12-13T08:05:00Z')], { id: 5, lastRun: null })),
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["implement", "live"], Strings(v.GetProperty("older")));
        Assert.Equal(["triage"], Strings(v.GetProperty("noRun")));
    }

    [Fact]
    public void While_triage_runs_the_bar_says_Triaging_and_offers_nothing_to_press()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const jobs = [{ job: { id: 'j1', workItemId: '1', kind: 'triage', isActive: true, status: 'running', createdAt: '2026-11-30T10:05:00Z' } }];
            console.log(JSON.stringify(info(panel(ready, jobs))));
            """);
        if (r is not { } v) return;
        Assert.Equal("triaging", v.GetProperty("state").GetString());
        Assert.EndsWith("nothing to press", v.GetProperty("say").GetString());
        Assert.Equal(0, v.GetProperty("actions").GetArrayLength());
        Assert.Equal(0, v.GetProperty("menu").GetArrayLength());
    }

    [Fact]
    public void A_task_with_an_implement_job_running_shows_only_Stop()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const jobs = [{ job: { id: 'j1', workItemId: '1', kind: 'implement', isActive: true, status: 'running' } }];
            console.log(JSON.stringify(info(panel(ready, jobs))));
            """);
        if (r is not { } v) return;
        Assert.Equal(["live-log", "stop"], Strings(v.GetProperty("actions")));
        Assert.Equal(0, v.GetProperty("menu").GetArrayLength());
    }

    [Fact]
    public void A_task_in_the_pool_while_the_pool_is_stopped_offers_Run_pool()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const item = { ...ready, inPool: true };
            console.log(JSON.stringify({ stopped: info(panel(item, [], { pool: 'stopped' })), paused: info(panel(item, [], { pool: 'paused' })), running: info(panel(item, [], { pool: 'running' })) }));
            """);
        if (r is not { } v) return;
        var stopped = v.GetProperty("stopped");
        Assert.Equal("In the pool, but the pool is stopped", stopped.GetProperty("say").GetString());
        Assert.Equal(["Run pool"], Strings(stopped.GetProperty("primary")));
        Assert.Equal(["The pool is stopped"], Strings(stopped.GetProperty("reasons")));
        Assert.Equal("In the pool, but the pool is paused", v.GetProperty("paused").GetProperty("say").GetString());
        Assert.Equal("queued", v.GetProperty("running").GetProperty("state").GetString());
        Assert.Equal(0, v.GetProperty("running").GetProperty("primary").GetArrayLength());
    }

    [Fact]
    public void A_needs_human_task_asks_its_question_and_has_no_blue_Edit_task()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            console.log(JSON.stringify(info(panel({ id: 1, title: 'One', lastRun: { id: 'r' }, triage: { label: 'needs-human', reason: 'which database to use' } }))));
            """);
        if (r is not { } v) return;
        Assert.Equal("question", v.GetProperty("state").GetString());
        Assert.Equal(0, v.GetProperty("primary").GetArrayLength());
        Assert.DoesNotContain("edit-task", Strings(v.GetProperty("actions")));
        Assert.Equal(["triage-again", "close-task"], Strings(v.GetProperty("menu")));
    }

    [Fact]
    public void A_running_task_shows_the_step_and_since_when_for_a_job_and_a_pool_slot()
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
            Assert.Contains("since", s.GetProperty("say").GetString());
            Assert.Equal(["live-log", "stop"], Strings(s.GetProperty("actions")));
        }
        Assert.Contains("review 1", v.GetProperty("job").GetProperty("say").GetString());
        Assert.Contains("gate", v.GetProperty("slot").GetProperty("say").GetString());
    }

    [Fact]
    public void The_bar_styles_use_tokens_only_and_wrap_at_phone_width()
    {
        var lines = WwwrootFiles.Read("app.css").Split('\n').Where(l => l.Contains(".nbar", StringComparison.Ordinal) || l.Contains(".nb-", StringComparison.Ordinal) || l.TrimStart().StartsWith(".stage-reason", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(lines);
        foreach (var l in lines.Where(l => !l.Contains("@media", StringComparison.Ordinal)))
            Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b|rgba?\(", l);
        Assert.Contains(lines, l => l.Contains("@media (max-width: 640px)", StringComparison.Ordinal) && l.Contains(".nb-acts", StringComparison.Ordinal));
        Assert.DoesNotContain(".next-banner", WwwrootFiles.Read("app.css"), StringComparison.Ordinal);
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
    public void Implement_now_calls_POST_start_for_the_task_and_Add_to_the_pool_posts_the_pool()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const api = await import('./api.js');
            globalThis.window = globalThis;
            const p = panel({ ...ready, id: 7 });
            const click = async action => {
              const b = visible(p, e => e.attrs['data-action'] === action)[0];
              b.listeners.click({ currentTarget: b });
              await new Promise(r => setTimeout(r, 300));
            };
            await click('implement');
            await click('add-to-pool');
            console.log(JSON.stringify(api.calls.filter(c => c.url).map(c => c.url)));
            """, RecordingApi);
        if (r is not { } v) return;
        Assert.Equal(["/projects/k/tasks/7/start", "/projects/k/pool"], Strings(v));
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
    public void The_task_panel_path_shows_Running_for_an_implement_job_and_Triaging_for_a_triage_job()
    {
        // The panel gets the jobs of /runs ({ job }) and the running map of runningOf: the same inputs renderTaskPanel builds.
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const { runningOf } = await import('./pipeline.js');
            const runs = { jobs: [{ job: { id: 'j1', workItemId: 1, kind: 'implement', isActive: true, status: 'running', step: 'Gate', startedAt: '2026-11-30T10:05:00Z' } }] };
            const running = runningOf({ items: [ready], poolRunning: {} }, runs.jobs).get('1') || null;
            const p = detailPanel('k', ready, card(), { tab: 'progress' }, () => {}, runs.jobs, async () => {}, null, null, { from: 'tasks', pool: 'running', running });
            const triageRuns = [{ job: { id: 'j2', workItemId: 1, kind: 'triage', isActive: true, status: 'running' } }];
            const q = detailPanel('k', ready, card(), { tab: 'progress' }, () => {}, triageRuns, async () => {}, null, null, { from: 'tasks', pool: 'running', running: runningOf({}, triageRuns).get('1') || null });
            console.log(JSON.stringify({ implementing: info(p), triaging: info(q) }));
            """);
        if (r is not { } v) return;
        Assert.StartsWith("Running: gate", v.GetProperty("implementing").GetProperty("say").GetString());
        Assert.Equal("triaging", v.GetProperty("triaging").GetProperty("state").GetString());
    }

    [Fact]
    public void The_pool_run_address_opens_the_confirm_dialog_of_pool_js_and_the_bar_goes_there()
    {
        var js = WwwrootFiles.Read("js/pool.js");
        Assert.Contains("rest[0] === 'run'", js, StringComparison.Ordinal);
        Assert.Contains("runPool(run.resume)", js, StringComparison.Ordinal);
        Assert.Contains("title: 'Run this pool?'", js, StringComparison.Ordinal);
        Assert.Contains("/pool/run`", WwwrootFiles.Read("js/nextbar.js"), StringComparison.Ordinal);
    }

    [Fact]
    public void An_agent_ready_task_already_in_the_pool_shows_no_Implement_now_on_the_bar_only_in_the_menu()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + "console.log(JSON.stringify(info(panel({ ...ready, inPool: true }))));");
        if (r is not { } v) return;
        Assert.DoesNotContain("implement", Strings(v.GetProperty("actions")));
        Assert.Contains("implement", Strings(v.GetProperty("menu")));
    }
}
