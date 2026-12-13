using Autopilot.Core;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Xunit;

namespace Autopilot.Web.Tests;

/// <summary>
/// #509: on a single-task run (no pool) the next-step bar and the step chips say what really happened: the pull request's own
/// tracker, the running step and its start, one Triage chip, a skipped Spec, and a filled Done once the merge is seen.
/// </summary>
public sealed class SingleRunTruthTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 2, 10, 0, 0, TimeSpan.Zero);

    private static AgentRunRecord Run(long id, string role, int minute, bool? ok = true, string? error = null) =>
        new(id, "7", "run-1", role, null, 1, T0.AddMinutes(minute), T0.AddMinutes(minute + 1), ok, TokenUsage.Zero, null, null, error);

    [Theory]
    [InlineData("https://dev.azure.com/org/project/_git/repo/pullrequest/12", "Merge the PR in Azure DevOps")]
    [InlineData("https://org.visualstudio.com/project/_git/repo/pullrequest/12", "Merge the PR in Azure DevOps")]
    [InlineData("https://github.com/owner/repo/pull/12", "Merge the PR on GitHub")]
    [InlineData(null, "Merge the draft")]
    public void The_draft_bar_names_the_tracker_of_the_pull_request(string? url, string words)
    {
        var r = PipelineLiveStepsTests.RunNode($$"""
            const nb = await import('./nextbar.js');
            const item = { id: '1', triage: { label: 'agent-ready' }, lastRun: { id: 3, gateVerdict: 'passed', pullRequest: {{(url is null ? "null" : $"'{url}'")}} } };
            console.log(JSON.stringify(nb.barModel(nb.barFacts(item, { dots: [{ id: 'merge', state: 'current' }] }, [])).line));
            """);
        if (r is not { } v) return;
        Assert.Contains(words, v.GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_running_bar_calls_the_pull_request_step_PR_when_the_chip_is_worded_PR()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { currentStep } = await import('./pipeline.js');
            const at = chip => currentStep({ stages: [{ id: 'merge', step: 'Merge', state: 'current', subSteps: [chip] }] }).name;
            console.log(JSON.stringify([at({ name: 'Draft PR', label: 'PR', state: 'current' }), at({ name: 'Draft PR', state: 'current' })]));
            """);
        if (r is not { } v) return;
        Assert.Equal("""["PR","Draft PR"]""", v.GetRawText());
    }

    [Fact]
    public void The_running_bar_names_the_current_step_and_counts_from_its_start()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const nb = await import('./nextbar.js');
            const { currentStep } = await import('./pipeline.js');
            const clock = t => `${String(new Date(t).getHours()).padStart(2, '0')}:${String(new Date(t).getMinutes()).padStart(2, '0')}`;
            const item = { id: '1', triage: { label: 'agent-ready' } };
            // The job began long before the step; it has no progress line yet, so its status is "running".
            const jobs = [{ job: { id: 'j', workItemId: '1', kind: 'implement', isActive: true, status: 'running', startedAt: '2026-01-02T08:00:00Z' } }];
            const steps = { stages: [
              { id: 'build', step: 'Build', state: 'done', subSteps: [{ name: 'Code', state: 'done' }] },
              { id: 'review', step: 'Review', state: 'current', subSteps: [{ name: 'Review (attempt 2)', state: 'current', since: '2026-01-02T10:05:00Z' }] },
            ] };
            const say = (current, j = jobs) => nb.barModel(nb.barFacts(item, {}, j, { current })).say;
            const note = [{ job: { ...jobs[0].job, step: 'recheck: a pool merges it there' } }];
            console.log(JSON.stringify({
              chip: say(currentStep(steps)), since: clock('2026-01-02T10:05:00Z'), none: say(null),
              between: say(currentStep({ stages: [{ id: 'approve', step: 'Approve', state: 'current', subSteps: [] }] }), note),
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal($"Running: review · since {v.GetProperty("since").GetString()} · nothing to press", v.GetProperty("chip").GetString());
        // No step is known: no made-up name "running" and no time of the run's start. A progress sentence is not a step name.
        Assert.Equal("Running: starting · nothing to press", v.GetProperty("none").GetString());
        Assert.Equal("Running: approve · nothing to press", v.GetProperty("between").GetString());
    }

    [Fact]
    public void A_task_triaged_again_shows_the_latest_triage_on_its_step_and_the_log_keeps_both()
    {
        var runs = new[] { Run(1, AgentRunRoles.Triage, 0), Run(2, AgentRunRoles.Triage, 30, ok: false) };

        var triage = PipelineRunView.StagesOf(runs, null).Single(s => s.Id == "intake");

        Assert.Empty(triage.SubSteps);
        Assert.True(triage.RunFailed);
        Assert.Equal(2, PipelineRunView.LogOf(runs).Single().Lines.Count);
    }

    [Fact]
    public void A_skipped_Spec_is_logged_as_skipped_not_as_a_problem()
    {
        var line = Assert.Single(PipelineRunView.LogOf([Run(1, AgentRunRoles.Spec, 0, ok: null, error: "not a UI task")]).Single().Lines);

        Assert.Equal("skipped", line.State);
        Assert.False(line.Problem);
        Assert.Equal("not a UI task", line.Message);
    }

    [Fact]
    public void A_seen_merge_fills_Done_in_a_project_that_verifies_nothing()
    {
        var noVerify = PipelineShape.Legacy with { Dev = false, Prod = false };
        var merged = new PipelineInput(TriageLabel: "agent-ready", HasRun: true, RunOutcome: "published", GateVerdict: "passed", HumanDecision: "merged");
        string Done(PipelineInput i, PipelineShape shape) => PipelineSteps.Dots(i, shape).Single(d => d.Id == "done").State;

        Assert.Equal(DotState.Done, Done(merged, noVerify));
        // The line under the steps still says it was merged.
        Assert.Equal("Merged", PipelineSteps.StatusOf(merged, PipelineSteps.Dots(merged, noVerify))!.Text);
        // A verification is still ahead, or the work is only in the pool's branch: not done.
        Assert.Equal(DotState.Pending, Done(merged, PipelineShape.Legacy));
        Assert.Equal(DotState.Pending, Done(merged with { HumanDecision = null, MergedInto = "Merged into autopilot/pool" }, noVerify));
    }

    [Fact]
    public void Last_activity_is_the_merge_time_once_the_merge_is_recorded()
    {
        var run = new RunRecord(1, "p", "7", null, T0, T0.AddMinutes(5), "published", "passed", false, true, HumanDecision.Merged, T0.AddHours(3), null, null);

        var meta = PipelineSteps.DetailOf(new WorkItemListEntry("7", "Task", null, "Active", null, null, run, false, null), 0).Meta;

        Assert.Contains(meta, m => m.Text == "last activity 2026-01-02 13:00 UTC");
    }
}
