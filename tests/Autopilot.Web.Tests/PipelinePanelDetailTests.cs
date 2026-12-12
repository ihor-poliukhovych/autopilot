using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;

namespace Autopilot.Web.Tests;

/// <summary>
/// #495, ADR 0158: the Pipeline panel says who did each sub-step, groups a review that ran more than once by round with the fix inside,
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
        Assert.Equal(["Red test:claude-opus-5-5", "Fix:claude-sonnet-5-5", "Green test:", "Review:claude-opus-5-5"], build.Select(c => $"{c.Name}:{c.Model}"));
        Assert.Equal(["opus", "sonnet", "code", "opus"], build.Select(c => c.By));
    }

    [Fact]
    public void Two_review_rounds_are_grouped_with_their_verdict_and_the_fix_round_inside()
    {
        var stages = PipelineLiveSteps.StagesOf([
            Run(1, AgentRunRoles.Builder, 0, 1),
            Run(2, AgentRunRoles.Reviewer, 3, 1, outcome: ReviewerOutcomes.ChangesAsked, details: ReviewerOutcomes.Details(2)),
            Run(3, AgentRunRoles.Builder, 5, 2, model: "claude-sonnet-5-5"),
            Run(4, AgentRunRoles.Reviewer, 8, 2, outcome: ReviewerOutcomes.Approved, details: ReviewerOutcomes.Details(0)),
            Run(5, AgentRunRoles.SecondOpinion, 10, 2, model: "claude-fable-5-2"),
        ], null, shape: PipelineShape.Legacy with { SecondOpinion = true });

        Assert.DoesNotContain(stages, s => s.Id == "review");
        var build = Stage(stages, "build").SubSteps;
        Assert.Equal(["Code", "Review", "Code", "Review", "2nd opinion"], build.Select(c => c.Name));
        // The first Code and the 2nd opinion stand outside the rounds; the fix is inside the round that asked for it.
        Assert.Equal([null, 1, 1, 2, null], build.Select(c => c.Group));
        Assert.Equal([null, "Changes asked", null, "Approved", null], build.Select(c => c.Verdict));
        Assert.Equal([null, "Review: 2 findings", "Fix round", null, null], build.Select(c => c.Label));
        Assert.All(build, c => Assert.Equal(DotState.Done, c.State));
        Assert.Equal("claude-sonnet-5-5", build[2].Model);
        Assert.Equal("fable", build[4].By);
    }

    [Fact]
    public void One_approving_round_is_a_single_Review_chip_with_no_group()
    {
        var stages = PipelineLiveSteps.StagesOf([
            Run(1, AgentRunRoles.Builder, 0, 1),
            Run(2, AgentRunRoles.Reviewer, 3, 1, outcome: ReviewerOutcomes.Approved, details: ReviewerOutcomes.Details(1)),
        ], null);

        var review = Assert.Single(Stage(stages, "build").SubSteps, c => c.Name == "Review");
        Assert.Null(review.Group);
        Assert.Null(review.Label);
        Assert.Equal("approved, 1 finding", review.Hint);
        // A run that recorded no model names nobody.
        Assert.Null(review.By);
        Assert.DoesNotContain(Stage(stages, "build").SubSteps, c => c.Name == "2nd opinion");
    }

    [Fact]
    public void A_stored_verdict_wins_over_what_followed_the_round_and_a_running_round_has_none_yet()
    {
        var stages = PipelineLiveSteps.StagesOf([
            Run(1, AgentRunRoles.Builder, 0, 1),
            Run(2, AgentRunRoles.Reviewer, 3, 1, outcome: ReviewerOutcomes.Approved, details: ReviewerOutcomes.Details(1)),
            Run(3, AgentRunRoles.Reviewer, 6, 2, ok: null),
        ], null);

        var review = Stage(stages, "build").SubSteps.Where(c => c.Name == "Review").ToList();
        Assert.Equal([1, 2], review.Select(c => c.Group));
        Assert.Equal(["Approved", null], review.Select(c => c.Verdict));
        Assert.Equal(DotState.Current, review[1].State);
    }

    [Fact]
    public void A_failed_fix_round_fails_Build()
    {
        var stages = PipelineLiveSteps.StagesOf([
            Run(1, AgentRunRoles.Builder, 0, 1),
            Run(2, AgentRunRoles.Reviewer, 3, 1, outcome: ReviewerOutcomes.ChangesAsked),
            Run(3, AgentRunRoles.Builder, 5, 2, ok: false),
        ], null);

        Assert.Equal(DotState.Problem, Stage(stages, "build").State);
        var chips = Stage(stages, "build").SubSteps;
        Assert.Equal("Review: changes asked", chips[1].Label);
        Assert.Equal("Fix round", chips[2].Label);
    }

    [Fact]
    public void The_PR_review_waits_for_a_person_while_the_draft_does_and_is_done_after_the_merge()
    {
        PipelineStage[] stages = [.. PipelineLiveSteps.StagesOf([Run(1, AgentRunRoles.Builder, 0, 1), Run(2, AgentRunRoles.DraftPr, 4)], null)];
        string Review(string merge) => Stage(PipelineSteps.WithDots(stages, [new PipelineDot("Merge", merge, "merge")]), "merge").SubSteps.Single(c => c.Name == "PR review").State;

        Assert.Equal(DotState.Pending, Review(DotState.Pending));
        Assert.Equal(DotState.Waiting, Review(DotState.Current));
        Assert.Equal(DotState.Done, Review(DotState.Done));
        Assert.Equal(DotState.Problem, Review(DotState.Problem));
        Assert.Equal("human", Stage(stages, "merge").SubSteps.Single(c => c.Name == "PR review").By);
        // Nothing waits, so the panel does not refresh for it.
        Assert.False(PipelineLiveSteps.IsLive(PipelineSteps.WithDots(stages, [new PipelineDot("Merge", DotState.Current, "merge")])));
    }

    [Fact]
    public void Every_gate_rule_of_GATE_md_is_listed_on_one_check()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "docs", "GATE.md"))) folder = folder.Parent;
        Assert.NotNull(folder);
        var table = File.ReadAllText(Path.Combine(folder.FullName, "docs", "GATE.md")).ReplaceLineEndings("\n");
        table = table[table.IndexOf("\n## Rules\n", StringComparison.Ordinal)..];
        table = table[..table.IndexOf("All rules run every time", StringComparison.Ordinal)];
        var ids = System.Text.RegularExpressions.Regex.Matches(table, @"^\| `([a-z]+\.[a-z-]+)` \|", System.Text.RegularExpressions.RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value).ToList();
        Assert.True(ids.Count > 10);
        Assert.All(ids, id => Assert.Single(PipelineLiveSteps.GateRules, r => r.Value.Split(", ").Contains(id)));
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
        var review = status == "completed" ? DotState.Done : status == "abandoned" ? DotState.Pending : DotState.Waiting;
        Assert.Equal(["Draft PR:done", $"PR review:{review}", $"Merged:{mergedState}"], merge.SubSteps.Select(c => $"{c.Name}:{c.State}"));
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
        Assert.Equal(["done", "done", "done"], chips.Select(c => c.GetProperty("state").GetString()));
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
        Assert.Equal("waiting", chips[1].GetProperty("state").GetString());
        Assert.NotEqual("done", chips[2].GetProperty("state").GetString());
        Assert.Null(new RunStore(ui.Workspace, "demo").Get(runId)!.HumanDecision);
    }

    [Fact]
    public async Task A_draft_closed_without_a_merge_is_shown_and_records_nothing()
    {
        const string url = "https://dev.azure.com/o/p/_git/r/pullrequest/4953";
        var (ui, runId) = await PublishedAsync(new FakeReader(DraftMerges.Abandoned), url);
        await using var owned = ui;

        var (_, steps) = await ui.GetAsync("/api/projects/demo/tasks/5/steps");

        var merged = MergeOf(steps).GetProperty("subSteps")[2];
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
    public void A_chip_has_a_badge_for_who_did_it_and_two_rounds_fold_the_older_one()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { chipText, detailPanel } = await import('./pipeline.js');
            const card = { detail: { meta: [], result: '-', note: '-' }, dots: [], stages: [{ step: 'Build', id: 'build', state: 'done', subSteps: [] }, { step: 'Merge', id: 'merge', state: 'current', subSteps: [] }] };
            const steps = { live: true, log: [], cost: { total: 'n/a', rows: [] }, models: [], stages: [
              { step: 'Build', id: 'build', state: 'done', subSteps: [
                { name: 'Red test', state: 'done', model: 'claude-opus-5-5', by: 'opus', attempt: 1 }, { name: 'Fix', state: 'done', model: 'claude-sonnet-5-5', by: 'sonnet', attempt: 1 },
                { name: 'Green test', state: 'done', by: 'code', attempt: 1 }, { name: 'Review', state: 'done', label: 'Review: 2 findings', verdict: 'Changes asked', group: 1, attempt: 1 },
                { name: 'Fix', state: 'done', label: 'Fix round', group: 1, attempt: 1 }, { name: 'Review', state: 'done', verdict: 'Approved', group: 2, attempt: 1 },
                { name: '2nd opinion', state: 'done', attempt: 1 }] },
              { step: 'Merge', id: 'merge', state: 'current', subSteps: [{ name: 'Draft PR', state: 'done', label: 'PR 57', href: 'https://dev.azure.com/o/p/_git/r/pullrequest/57' }, { name: 'PR review', state: 'waiting', by: 'human' }, { name: 'Merged', state: 'pending' }] }] };
            const panel = detailPanel('k', { id: 7, title: 't' }, card, { tab: 'progress' }, () => {}, [], async () => {}, steps);
            const stage = n => find(panel, e => e.tag === 'li' && e.attrs['data-stage'] === n)[0] || null;
            const names = n => find(stage(n), e => has(e, 'sname')).map(e => text(e));
            const badges = n => find(stage(n), e => e.attrs['data-part'] === 'who').map(e => `${e.attrs.class}:${text(e)}`);
            const heads = () => find(stage('Build'), e => e.tag === 'button' && has(e, 'attempt-head'));
            const folded = () => find(stage('Build'), e => has(e, 'substeps-group')).map(e => e.attrs.hidden !== undefined && e.attrs.hidden !== false);
            const before = { heads: heads().map(e => `${text(find(e, x => has(x, 'attempt-text'))[0])}|${e.attrs['aria-expanded']}`), folded: folded() };
            heads()[0].listeners.click();
            const after = { expanded: heads()[0].attrs['aria-expanded'], folded: folded() };
            const links = find(stage('Merge'), e => e.tag === 'a').map(e => e.attrs.href);
            console.log(JSON.stringify({ one: chipText({ name: 'Fix', model: 'claude-sonnet-5-5' }), build: names('Build'), merge: names('Merge'), buildBadges: badges('Build'), mergeBadges: badges('Merge'),
              before, after, node: stage('Merge').attrs.class, links }));
            """);
        if (r is not { } v) return;
        string[] Texts(JsonElement e) => [.. e.EnumerateArray().Select(x => x.GetString()!)];
        Assert.Equal("Fix", v.GetProperty("one").GetString());
        Assert.Equal(["Red test", "Fix", "Green test", "Review: 2 findings", "Fix round", "Review", "2nd opinion"], Texts(v.GetProperty("build")));
        Assert.Equal(["PR 57", "PR review", "Merged"], Texts(v.GetProperty("merge")));
        Assert.Equal(["who opus:OPUS", "who sonnet:SONNET", "who code:CODE"], Texts(v.GetProperty("buildBadges")));
        Assert.Equal(["who human:HUMAN"], Texts(v.GetProperty("mergeBadges")));
        Assert.Equal(["Round 1 · Changes asked|false", "Round 2|true"], Texts(v.GetProperty("before").GetProperty("heads")));
        Assert.Equal([true, false], v.GetProperty("before").GetProperty("folded").EnumerateArray().Select(x => x.GetBoolean()));
        Assert.Equal("true", v.GetProperty("after").GetProperty("expanded").GetString());
        Assert.Equal([false, false], v.GetProperty("after").GetProperty("folded").EnumerateArray().Select(x => x.GetBoolean()));
        Assert.Equal("stage current", v.GetProperty("node").GetString());
        Assert.Equal(["https://dev.azure.com/o/p/_git/r/pullrequest/57"], Texts(v.GetProperty("links")));
    }
}
