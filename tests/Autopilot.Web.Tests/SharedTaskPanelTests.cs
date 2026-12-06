using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// The one detail panel of the Tasks and the Pipeline page (D-036): tabs Task, Pipeline (only when the task went through
/// the pipeline) and System diff. From Tasks it opens on Task, from Pipeline on Pipeline.
/// </summary>
public sealed class SharedTaskPanelTests
{
    private static JsonElement? RunPanel(string body, string? api = null) => PipelineLiveStepsTests.RunNode(body, api);

    // An api.js that records the posts and has every export the page modules import (tasks.js reaches attachments.js).
    private const string TriageApi = "export const calls = []; export const get = async () => ({}); export const post = async (url, body) => { calls.push({ url, body }); return {}; }; export const put = async () => ({}); export const del = async () => ({}); export const upload = async () => ({}); export class ApiError extends Error {}";

    private const string Setup = """
        const { detailPanel, panelTabs, resolveTab, tabFromRest, taskHash } = await import('./pipeline.js');
        const card = (extra = {}) => ({ detail: { meta: [], result: '-', note: '-' }, stages: [], dots: [{ step: 'Merge', state: 'pending' }], outsideAutopilot: false, ...extra });
        const info = p => ({
          tabs: find(p, e => e.attrs['data-tab']).map(e => `${e.attrs['data-tab']}:${text(e)}`),
          selected: find(p, e => e.attrs['aria-selected'] === 'true').map(e => e.attrs['data-tab']),
          task: find(p, e => e.attrs['data-part'] === 'task-tab').length,
          ownTask: find(p, e => e.attrs['data-own'] === 'task-body').length,
          stepper: find(p, e => has(e, 'stepper')).length,
        });
        const taskBody = () => { const el = document.createElement('div'); el.setAttribute('data-own', 'task-body'); return el; };

        """;

    [Fact]
    public void From_the_Pipeline_page_the_panel_opens_on_Pipeline_and_offers_Task_and_System_diff()
    {
        var r = RunPanel(Setup + """
            const item = { id: 7, title: 'Seven', lastRun: { id: 'r1' } };
            const p = detailPanel('k', item, card({ hasSystemDiff: true }), { tab: null }, () => {}, [], async () => {}, null, null, { from: 'pipeline', taskTab: taskBody() });
            console.log(JSON.stringify(info(p)));
            """);
        if (r is not { } v) return;
        Assert.Equal(["task:Task", "progress:Pipeline", "diff:System diff"], v.GetProperty("tabs").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["progress"], v.GetProperty("selected").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(1, v.GetProperty("stepper").GetInt32());
        Assert.Equal(0, v.GetProperty("ownTask").GetInt32());
    }

    // #571, D-055: the tabs sit at the very top with "Open in a new tab" and x, then the big number and the title.
    [Fact]
    public void The_tabs_come_first_then_the_head_with_its_actions_only_outside_the_Task_tab()
    {
        var r = RunPanel(Setup + """
            const item = { id: 7, title: 'Seven', lastRun: { id: 'r1' }, triage: { verdict: 'agent-ready' } };
            let closed = 0;
            const onClose = () => { closed++; };
            const p = detailPanel('k', item, card(), { tab: null }, () => {}, [], async () => {}, { questions: [
              { question: 'Wait for 307?', askedAt: '2026-11-29T08:30:00Z', answer: 'Yes', answeredAt: '2026-11-29T09:12:00Z' }] }, null,
              { from: 'pipeline', taskTab: taskBody(), onClose });
            const kids = p.kids.filter(k => k && k.tag);
            find(p, e => e.attrs['data-action'] === 'close-panel')[0].listeners.click();
            const onTask = detailPanel('k', item, card(), { tab: 'task' }, () => {}, [], async () => {}, null, null, { from: 'pipeline', taskTab: taskBody() });
            console.log(JSON.stringify({
              order: kids.map(k => [...k.set][0]), closed,
              train: text(find(p, e => has(e, 'train'))[0]),
              newTab: find(p, e => e.attrs['data-action'] === 'open-new-tab').map(e => e.attrs.target),
              acts: find(p, e => e.attrs['data-action'] === 'edit-task' || e.attrs['data-action'] === 'triage-again').map(text),
              onTaskActs: find(onTask, e => e.attrs['data-action'] === 'edit-task' || e.attrs['data-action'] === 'triage-again').length,
              noClose: find(onTask, e => e.attrs['data-action'] === 'close-panel').length,
              sections: find(p, e => e.tag === 'h4').map(e => [...e.set].join(' ')),
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["tabs", "rp-head"], v.GetProperty("order").EnumerateArray().Take(2).Select(x => x.GetString()));
        Assert.Equal(1, v.GetProperty("closed").GetInt32());
        Assert.Equal("#7", v.GetProperty("train").GetString());
        Assert.Equal(["_blank"], v.GetProperty("newTab").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["Edit task", "Triage again"], v.GetProperty("acts").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("onTaskActs").GetInt32());
        Assert.Equal(0, v.GetProperty("noClose").GetInt32());
        Assert.All(v.GetProperty("sections").EnumerateArray(), x => Assert.Equal("sec", x.GetString()));
        Assert.True(v.GetProperty("sections").GetArrayLength() >= 2);
    }

    // #597: a task that was never triaged shows a visible Run triage button that calls the triage endpoint.
    [Fact]
    public void A_not_triaged_task_shows_Run_triage_which_posts_to_the_triage_endpoint_and_a_triaged_task_does_not()
    {
        var r = RunPanel(Setup + """
            const { calls } = await import('./api.js');
            const make = item => detailPanel('k', item, card(), { tab: null }, () => {}, [], async () => {}, null, null, { from: 'pipeline', taskTab: taskBody() });
            const runs = p => find(p, e => e.attrs['data-action'] === 'run-triage');
            const untriaged = make({ id: 7, title: 'Seven', lastRun: { id: 'r1' } });
            const triaged = make({ id: 8, title: 'Eight', lastRun: { id: 'r1' }, triage: { verdict: 'agent-ready' } });
            const btn = runs(untriaged)[0];
            await btn.listeners.click({ currentTarget: btn });
            await new Promise(r => setTimeout(r, 50));
            console.log(JSON.stringify({
              untriaged: runs(untriaged).map(text),
              triaged: runs(triaged).length,
              triagedAgain: find(triaged, e => e.attrs['data-action'] === 'triage-again').length,
              urls: calls.map(c => c.url),
            }));
            """, TriageApi);
        if (r is not { } v) return;
        Assert.Equal(["Run triage"], v.GetProperty("untriaged").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("triaged").GetInt32());
        Assert.Equal(1, v.GetProperty("triagedAgain").GetInt32());
        Assert.Contains("/tasks/7/triage", v.GetProperty("urls").EnumerateArray().Select(x => x.GetString()).Single(u => u!.Contains("triage")));
    }

    [Fact]
    public void From_the_Tasks_page_the_same_panel_opens_on_Task_and_shows_the_task_body()
    {
        var r = RunPanel(Setup + """
            const item = { id: 7, title: 'Seven', lastRun: { id: 'r1' } };
            const p = detailPanel('k', item, card(), { tab: null }, () => {}, [], async () => {}, null, null, { from: 'tasks', taskTab: taskBody() });
            console.log(JSON.stringify(info(p)));
            """);
        if (r is not { } v) return;
        Assert.Equal(["task:Task", "progress:Pipeline", "diff:System diff"], v.GetProperty("tabs").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["task"], v.GetProperty("selected").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(1, v.GetProperty("task").GetInt32());
        Assert.Equal(1, v.GetProperty("ownTask").GetInt32());
        Assert.Equal(0, v.GetProperty("stepper").GetInt32());
    }

    [Fact]
    public void A_task_that_never_went_through_the_pipeline_has_no_Pipeline_tab_on_either_page()
    {
        var r = RunPanel(Setup + """
            const item = { id: 8, title: 'Eight', lastRun: null };
            const c = card({ outsideAutopilot: true });
            const fromPipeline = info(detailPanel('k', item, c, { tab: null }, () => {}, [], async () => {}, null, null, { from: 'pipeline', taskTab: taskBody() }));
            const fromTasks = info(detailPanel('k', item, c, { tab: 'progress' }, () => {}, [], async () => {}, null, null, { from: 'tasks', taskTab: taskBody() }));
            const withSteps = panelTabs(item, c, { live: true, cost: { rows: [] } });
            console.log(JSON.stringify({ fromPipeline, fromTasks, withSteps,
              rest: [tabFromRest(['8', 'task']), tabFromRest(['8', 'diff']), tabFromRest(['8'])],
              hashes: [taskHash('k', 8, 'task'), taskHash('k', 8, 'progress'), taskHash('k', 8, 'diff')] }));
            """);
        if (r is not { } v) return;
        foreach (var name in new[] { "fromPipeline", "fromTasks" })
        {
            Assert.Equal(["task:Task"], v.GetProperty(name).GetProperty("tabs").EnumerateArray().Select(x => x.GetString()));
            Assert.Equal(["task"], v.GetProperty(name).GetProperty("selected").EnumerateArray().Select(x => x.GetString()));
        }

        // A running step makes it a pipeline task even before the card knows.
        Assert.Equal(["task", "progress"], v.GetProperty("withSteps").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("task", v.GetProperty("rest")[0].GetString());
        Assert.Equal("diff", v.GetProperty("rest")[1].GetString());
        Assert.Equal(JsonValueKind.Null, v.GetProperty("rest")[2].ValueKind);
        Assert.Equal(["#/p/k/pipeline/8/task", "#/p/k/pipeline/8", "#/p/k/pipeline/8/diff"], v.GetProperty("hashes").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public async Task The_card_read_gives_one_task_and_its_card_for_a_task_outside_the_loaded_page()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "Panel task", body = "Do it." });

        var (_, body) = await ui.GetAsync("/api/projects/demo/tasks/1/card");

        Assert.Equal("Panel task", body.GetProperty("item").GetProperty("title").GetString());
        Assert.True(body.GetProperty("card").GetProperty("outsideAutopilot").GetBoolean());
        Assert.Equal(7, body.GetProperty("card").GetProperty("dots").GetArrayLength());
    }

    [Fact]
    public void A_task_opened_by_address_beyond_the_loaded_list_still_gets_its_title_and_Pipeline_tab()
    {
        if (TasksHarness.Run("panel-missing") is not { } r) return;
        Assert.Equal(["task", "progress"], r.GetProperty("tabs").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("Task nine", r.GetProperty("title").GetString());
        Assert.Contains("GET /tasks/9/card", r.GetProperty("calls").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(1, r.GetProperty("lists").GetInt32());
    }

    [Fact]
    public void The_Tasks_page_draws_its_detail_in_the_shared_panel_on_the_Task_tab()
    {
        if (TasksHarness.Run("panel") is not { } r) return;
        Assert.Equal(["task"], r.GetProperty("tabs").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("task", r.GetProperty("selected").GetString());
        Assert.True(r.GetProperty("hasForm").GetBoolean());
        Assert.Equal(1, r.GetProperty("panels").GetInt32());
        Assert.Equal(["progress"], r.GetProperty("pipelineTabs").EnumerateArray().Select(x => x.GetString()));
    }
}
