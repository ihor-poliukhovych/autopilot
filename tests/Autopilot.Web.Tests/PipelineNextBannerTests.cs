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
}
