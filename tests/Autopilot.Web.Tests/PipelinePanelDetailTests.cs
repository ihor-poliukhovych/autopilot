using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;

namespace Autopilot.Web.Tests;

/// <summary>
/// #495: the Pipeline panel names the model of each Build chip, lists each review round with its verdict and the fix rounds between them,
/// and its Merge step follows the draft pull request a single-task run published on the tracker.
/// </summary>
public sealed class PipelinePanelDetailTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    private static AgentRunRecord Run(long id, string role, int minute, int? round = null, string? model = null, string? outcome = null, string? details = null, bool? ok = true) =>
        new(id, "7", "run-1", role, round, 1, T0.AddMinutes(minute), ok is null ? null : T0.AddMinutes(minute + 2), ok,
            TokenUsage.Zero, 0m, model, null, outcome, details);

    private static PipelineStage Stage(IReadOnlyList<PipelineStage> stages, string id) => stages.Single(s => s.Id == id);

    [Fact]
    public void Each_Build_chip_names_the_model_its_own_run_recorded_and_a_step_with_no_agent_names_none()
    {
        var stages = PipelineLiveSteps.StagesOf([
            Run(1, AgentRunRoles.RedTest, 0, model: "claude-opus-5-5"),
            Run(2, AgentRunRoles.Builder, 3, 1, model: "claude-sonnet-5-5"),
            Run(3, AgentRunRoles.GreenTest, 6, model: "claude-sonnet-5-5"),
            Run(4, AgentRunRoles.Reviewer, 8, 1, model: "claude-opus-5-5"),
        ], null, shape: new PipelineShape(Full: true, Spec: false, Dev: false, Prod: false, SecondOpinion: false, Setup: false));

        var build = Stage(stages, "build").SubSteps;
        Assert.Equal(["Red test:claude-opus-5-5", "Fix:claude-sonnet-5-5", "Green test:"], build.Select(c => $"{c.Name}:{c.Model}"));
        Assert.Equal("claude-opus-5-5", Stage(stages, "review").SubSteps[0].Model);
    }

    [Fact]
    public void Review_lists_each_round_with_the_stored_verdict_and_the_fix_round_between_them()
    {
        var stages = PipelineLiveSteps.StagesOf([
            Run(1, AgentRunRoles.Builder, 0, 1),
            Run(2, AgentRunRoles.Reviewer, 3, 1, outcome: ReviewerOutcomes.ChangesAsked, details: ReviewerOutcomes.Details(2)),
            Run(3, AgentRunRoles.Builder, 5, 2, model: "claude-sonnet-5-5"),
            Run(4, AgentRunRoles.Reviewer, 8, 2, outcome: ReviewerOutcomes.Approved, details: ReviewerOutcomes.Details(0)),
            Run(5, AgentRunRoles.SecondOpinion, 10, 2, model: "claude-fable-5-2"),
        ], null, shape: PipelineShape.Legacy with { SecondOpinion = true });

        var review = Stage(stages, "review");
        Assert.Equal(["Round 1: changes asked, 2 findings", "Fix round 1", "Round 2: approved", null], review.SubSteps.Select(c => c.Label));
        Assert.Equal(["Needs fix", "Fix round", "Approved", "2nd opinion"], review.SubSteps.Select(c => c.Name));
        Assert.All(review.SubSteps, c => Assert.Equal(DotState.Done, c.State));
        Assert.Equal("claude-sonnet-5-5", review.SubSteps[1].Model);
        // The fix round stays a round of Build too.
        Assert.Equal(2, Stage(stages, "build").SubSteps.Count);
    }

    [Fact]
    public void A_stored_verdict_wins_over_what_followed_the_round_and_a_running_round_names_only_its_number()
    {
        var stages = PipelineLiveSteps.StagesOf([
            Run(1, AgentRunRoles.Builder, 0, 1),
            Run(2, AgentRunRoles.Reviewer, 3, 1, outcome: ReviewerOutcomes.Approved, details: ReviewerOutcomes.Details(1)),
            Run(3, AgentRunRoles.Reviewer, 6, 2, ok: null),
        ], null);

        var review = Stage(stages, "review").SubSteps;
        Assert.Equal("Approved", review[0].Name);
        Assert.Equal("Round 1: approved, 1 finding", review[0].Label);
        Assert.Equal("Round 2", review[1].Label);
        Assert.Equal(DotState.Current, review[1].State);
    }

    [Fact]
    public void A_failed_fix_round_shown_in_Review_does_not_fail_Review()
    {
        var stages = PipelineLiveSteps.StagesOf([
            Run(1, AgentRunRoles.Builder, 0, 1),
            Run(2, AgentRunRoles.Reviewer, 3, 1, outcome: ReviewerOutcomes.ChangesAsked),
            Run(3, AgentRunRoles.Builder, 5, 2, ok: false),
        ], null);

        Assert.Equal(DotState.Problem, Stage(stages, "build").State);
        Assert.NotEqual(DotState.Problem, Stage(stages, "review").State);
    }

    [Theory]
    [InlineData("completed", "done", "done")]
    [InlineData("abandoned", "problem", "problem")]
    [InlineData("active", "pending", null)]
    [InlineData(null, "pending", null)]
    public void Merge_shows_the_draft_pull_request_with_a_link_and_follows_its_status(string? status, string mergedState, string? stageState)
    {
        const string url = "https://dev.azure.com/o/p/_git/r/pullrequest/57";
        var stages = PipelineLiveSteps.WithDraftPullRequest(PipelineLiveSteps.StagesOf([Run(1, AgentRunRoles.Builder, 0, 1), Run(2, AgentRunRoles.DraftPr, 4)], null), url, status);

        var merge = Stage(stages, "merge");
        Assert.Equal(["Draft PR:done", $"Merged:{mergedState}"], merge.SubSteps.Select(c => $"{c.Name}:{c.State}"));
        Assert.Equal("Draft PR 57", merge.SubSteps[0].Label);
        Assert.Equal(url, merge.SubSteps[0].Href);
        Assert.Equal(stageState, merge.State);
        Assert.Same(stages, PipelineLiveSteps.WithDraftPullRequest(stages, null, status));
    }

    [Fact]
    public void With_publisher_draft_false_the_chips_say_PR_and_keep_their_names()
    {
        const string url = "https://dev.azure.com/o/p/_git/r/pullrequest/57";
        var live = PipelineLiveSteps.StagesOf([Run(1, AgentRunRoles.Builder, 0, 1), Run(2, AgentRunRoles.DraftPr, 4)], null);

        var stages = PipelineLiveSteps.WithDraftPullRequest(live, url, "active", draft: false);

        Assert.Equal("PR 57", Stage(stages, "merge").SubSteps[0].Label);
        Assert.Equal("Draft PR", Stage(stages, "merge").SubSteps[0].Name);
        Assert.All(PipelineLiveSteps.WithDraftPullRequest(live, null, null, draft: false).SelectMany(s => s.SubSteps).Where(c => c.Name == "Draft PR"),
            c => Assert.Equal("PR", c.Label));
    }

    private sealed class FakeReader(string? status) : IDraftPullRequestReader
    {
        public int Calls { get; private set; }

        public bool Handles(AutopilotConfig config) => true;

        public Task<string?> StatusAsync(AutopilotConfig config, string repositoryFolder, string pullRequestUrl, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(status);
        }
    }

    private static async Task<(UiFixture Ui, long RunId)> PublishedAsync(IDraftPullRequestReader reader, string url)
    {
        var ui = new UiFixture();
        ui.Options.DraftPullRequests = reader;
        await ui.CreateProjectAsync();
        var run = new RunStore(ui.Workspace, "demo").Record(
            new ImplementResult("5", ImplementOutcome.Published, "The gate passed. A draft is waiting for a person.", "autopilot/5", url, new GateDecision(GateOutcome.Passed, [])),
            DateTimeOffset.UtcNow);
        return (ui, run.Id);
    }

    private static JsonElement MergeOf(JsonElement steps) =>
        steps.GetProperty("stages").EnumerateArray().Single(s => s.GetProperty("id").GetString() == "merge");

    [Fact]
    public async Task A_draft_completed_on_the_tracker_is_recorded_as_merged_and_Merge_links_to_it()
    {
        const string url = "https://dev.azure.com/o/p/_git/r/pullrequest/4951";
        var reader = new FakeReader(DraftMerges.Completed);
        var (ui, runId) = await PublishedAsync(reader, url);
        await using var owned = ui;

        var (_, steps) = await ui.GetAsync("/api/projects/demo/tasks/5/steps");

        var merge = MergeOf(steps);
        var chips = merge.GetProperty("subSteps").EnumerateArray().ToArray();
        Assert.Equal(url, chips[0].GetProperty("href").GetString());
        Assert.Equal(["done", "done"], chips.Select(c => c.GetProperty("state").GetString()));
        var run = new RunStore(ui.Workspace, "demo").Get(runId)!;
        Assert.Equal(HumanDecision.Merged, run.HumanDecision);
        Assert.Equal(url, run.PullRequest);

        // Recorded: the tracker is not asked again.
        await ui.GetAsync("/api/projects/demo/tasks/5/steps");
        Assert.Equal(1, reader.Calls);
    }

    [Fact]
    public async Task A_draft_that_still_waits_is_read_once_per_interval_and_records_nothing()
    {
        const string url = "https://dev.azure.com/o/p/_git/r/pullrequest/4952";
        var reader = new FakeReader(DraftMerges.Active);
        var (ui, runId) = await PublishedAsync(reader, url);
        await using var owned = ui;

        await ui.GetAsync("/api/projects/demo/tasks/5/steps");
        var (_, steps) = await ui.GetAsync("/api/projects/demo/tasks/5/steps");

        Assert.Equal(1, reader.Calls);
        var chips = MergeOf(steps).GetProperty("subSteps").EnumerateArray().ToArray();
        Assert.Equal("Draft PR 4952", chips[0].GetProperty("label").GetString());
        Assert.NotEqual("done", chips[1].GetProperty("state").GetString());
        Assert.Null(new RunStore(ui.Workspace, "demo").Get(runId)!.HumanDecision);
    }

    [Fact]
    public async Task A_draft_closed_without_a_merge_is_shown_and_records_nothing()
    {
        const string url = "https://dev.azure.com/o/p/_git/r/pullrequest/4953";
        var (ui, runId) = await PublishedAsync(new FakeReader(DraftMerges.Abandoned), url);
        await using var owned = ui;

        var (_, steps) = await ui.GetAsync("/api/projects/demo/tasks/5/steps");

        var merged = MergeOf(steps).GetProperty("subSteps")[1];
        Assert.Equal("problem", merged.GetProperty("state").GetString());
        Assert.Equal("closed without a merge", merged.GetProperty("note").GetString());
        Assert.Null(new RunStore(ui.Workspace, "demo").Get(runId)!.HumanDecision);
    }

    [Fact]
    public void A_run_stores_the_draft_pull_request_address_but_never_a_local_bundle_folder()
    {
        var decision = new GateDecision(GateOutcome.Passed, []);
        Assert.Equal("https://dev.azure.com/o/p/_git/r/pullrequest/9",
            RunStore.PullRequestOf(new ImplementResult("5", ImplementOutcome.Published, "m", "b", "https://dev.azure.com/o/p/_git/r/pullrequest/9", decision)));
        Assert.Null(RunStore.PullRequestOf(new ImplementResult("5", ImplementOutcome.Published, "m", "b", @"C:\work\.autopilot\runs\5", decision)));
        Assert.Null(RunStore.PullRequestOf(new ImplementResult("5", ImplementOutcome.Rejected, "m", "b", "https://dev.azure.com/o/p/_git/r/pullrequest/9", decision)));
    }

    [Fact]
    public void A_chip_says_its_label_and_its_model_and_a_stage_whose_chips_name_models_has_no_model_line()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { chipText, detailPanel } = await import('./pipeline.js');
            const card = { detail: { meta: [], result: '-', note: '-' }, dots: [], stages: [{ step: 'Build', id: 'build', state: 'done', subSteps: [] }, { step: 'Review', id: 'review', state: 'done', subSteps: [] }, { step: 'Merge', id: 'merge', state: 'current', subSteps: [] }] };
            const steps = { live: true, log: [], cost: { total: 'n/a', rows: [] }, models: [{ stage: 'Build', role: 'implementer', model: 'claude-sonnet-5-5' }, { stage: 'Review', role: 'reviewer', model: 'claude-opus-5-5' }], stages: [
              { step: 'Build', id: 'build', state: 'done', subSteps: [{ name: 'Red test', state: 'done', model: 'claude-opus-5-5' }, { name: 'Fix', state: 'done', model: 'claude-sonnet-5-5' }] },
              { step: 'Review', id: 'review', state: 'done', subSteps: [
                { name: 'Needs fix', state: 'done', label: 'Round 1: changes asked, 2 findings', attempt: 1 }, { name: 'Fix round', state: 'done', label: 'Fix round 1', attempt: 1 },
                { name: 'Needs fix', state: 'done', label: 'Round 2: changes asked, 1 finding', attempt: 1 }, { name: 'Fix round', state: 'done', label: 'Fix round 2', attempt: 1 },
                { name: 'Approved', state: 'done', label: 'Round 3: approved', attempt: 1 }] },
              { step: 'Merge', id: 'merge', state: 'current', subSteps: [{ name: 'Draft PR', state: 'done', label: 'Draft PR 57', href: 'https://dev.azure.com/o/p/_git/r/pullrequest/57' }, { name: 'Merged', state: 'pending' }] }] };
            const panel = detailPanel('k', { id: 7, title: 't' }, card, { tab: 'progress' }, () => {}, [], async () => {}, steps);
            const stage = n => find(panel, e => e.tag === 'li' && e.attrs['data-stage'] === n)[0] || null;
            const names = n => find(stage(n), e => has(e, 'sname')).map(e => text(e));
            const modelLine = n => { const el = find(stage(n), e => e.attrs['data-part'] === 'stage-model')[0]; return el ? text(el) : 'missing'; };
            const links = find(stage('Merge'), e => e.tag === 'a').map(e => e.attrs.href);
            console.log(JSON.stringify({ one: chipText({ name: 'Fix', model: 'claude-sonnet-5-5' }), build: names('Build'), review: names('Review'), buildModel: modelLine('Build'), reviewModel: modelLine('Review'), links }));
            """);
        if (r is not { } v) return;
        Assert.Equal("Fix · Sonnet 5.5", v.GetProperty("one").GetString());
        Assert.Equal(["Red test · Opus 5.5", "Fix · Sonnet 5.5"], v.GetProperty("build").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["Round 1: changes asked, 2 findings", "Fix round 1", "Round 2: changes asked, 1 finding", "Fix round 2", "Round 3: approved"],
            v.GetProperty("review").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("", v.GetProperty("buildModel").GetString());
        Assert.Equal("Opus 5.5", v.GetProperty("reviewModel").GetString());
        Assert.Equal(["https://dev.azure.com/o/p/_git/r/pullrequest/57"], v.GetProperty("links").EnumerateArray().Select(x => x.GetString()));
    }
}
