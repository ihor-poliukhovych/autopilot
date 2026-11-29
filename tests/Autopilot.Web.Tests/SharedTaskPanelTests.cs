using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// The one detail panel of the Tasks and the Pipeline page (D-036): tabs Task, Pipeline (only when the task went through
/// the pipeline) and System diff. From Tasks it opens on Task, from Pipeline on Pipeline.
/// </summary>
public sealed class SharedTaskPanelTests
{
    private static JsonElement? RunPanel(string body) => PipelineLiveStepsTests.RunNode(body);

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

    [Fact]
    public void From_the_Tasks_page_the_same_panel_opens_on_Task_and_shows_the_task_body()
    {
        var r = RunPanel(Setup + """
            const item = { id: 7, title: 'Seven', lastRun: { id: 'r1' } };
            const p = detailPanel('k', item, card(), { tab: null }, () => {}, [], async () => {}, null, null, { from: 'tasks', taskTab: taskBody() });
            console.log(JSON.stringify(info(p)));
            """);
        if (r is not { } v) return;
        Assert.Equal(["task:Task", "progress:Pipeline"], v.GetProperty("tabs").EnumerateArray().Select(x => x.GetString()));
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
