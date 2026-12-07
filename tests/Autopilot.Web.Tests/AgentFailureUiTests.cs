using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>#606: the Pool page says when the agent could not run, and the Pipeline shows no draft that does not exist.</summary>
public sealed class AgentFailureUiTests
{
    [Fact]
    public void The_banner_names_the_reason_and_says_to_run_the_pool_again()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const ps = await import('./poolstatus.js');
            console.log(JSON.stringify({
              text: ps.agentFailureText({ agentFailure: { reason: 'Claude Code is not signed in. Run claude once and sign in, then try again.' } }),
              none: ps.agentFailureText({}),
              event: ps.eventView({ event: 'AgentFailed', taskId: '1', detail: 'boom' }),
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal("The agent could not start: Claude Code is not signed in. Run claude once and sign in, then try again. Fix it and Run pool again",
            v.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, v.GetProperty("none").ValueKind);
        Assert.Equal("#1: the agent failed: boom", v.GetProperty("event").GetProperty("text").GetString());
    }

    [Fact]
    public void The_page_links_a_sign_in_problem_to_Settings_and_shows_the_banner_in_red()
    {
        var page = WwwrootFiles.Read("js/pool.js");
        Assert.Contains("label: 'Settings → account'", WwwrootFiles.Read("js/poolstatus.js"), StringComparison.Ordinal); // the state line's link (#858)
        Assert.Contains("pool-agent-failed", page, StringComparison.Ordinal);
        Assert.Contains("var(--red)", WwwrootFiles.Read("app.css").Split('\n').Single(l => l.StartsWith(".pool-agent-failed {", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public void A_run_that_ended_not_ready_is_no_draft_and_the_stats_show_no_drafts_count()
    {
        var input = new PipelineInput(TriageLabel: null, HasRun: true, RunOutcome: "notready");
        var dots = PipelineSteps.Dots(input);
        Assert.DoesNotContain(dots, d => d.Step == "Merge" && d.State == DotState.Current);
        Assert.False(PipelineSteps.ActionDue(dots).Label == "Review draft");

        var r = PipelineLiveStepsTests.RunNode("""
            const pl = await import('./pipeline-list.js');
            const items = [{ id: 1, title: 't', state: 'open', labels: [], lastRun: { id: 'r' } }];
            const cards = { 1: { dots: [], actionDue: false, actionLabel: null, labels: [] } };
            console.log(JSON.stringify(pl.statsOf(items, cards, new Map()).map(s => s.label)));
            """);
        if (r is not { } v) return;
        Assert.DoesNotContain("Drafts to review", v.EnumerateArray().Select(x => x.GetString()));
    }
}
