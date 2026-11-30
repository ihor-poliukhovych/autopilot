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
