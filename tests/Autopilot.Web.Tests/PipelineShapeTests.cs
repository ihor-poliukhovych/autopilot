using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>#414: the step data follows the project's pipeline and the task's whole history.</summary>
public sealed class PipelineShapeTests
{
    private static readonly PipelineShape None = new(false, false, false, false, false, false);
    private static readonly PipelineShape DevOnly = new(false, true, true, false, false, false);
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);

    private static string State(IReadOnlyList<PipelineDot> dots, string id) => dots.Single(d => d.Id == id).State;

    private static AgentRunRecord Run(long id, string role, int minute, int? round = null, bool? ok = true) =>
        new(id, "7", "run-1", role, round, 1, T0.AddMinutes(minute), T0.AddMinutes(minute + 1), ok, TokenUsage.Zero, 0m, null, null);

    [Fact]
    public void The_shape_is_read_from_the_config()
    {
        var shape = PipelineShape.Of(ConfigLoader.Parse("""{ "pipeline": "full", "spec": { "enabled": false }, "verify": { "environments": ["dev"] }, "commands": { "setup": "npm ci" } }"""));

        Assert.Equal(new PipelineShape(true, false, true, false, false, true), shape);
    }

    [Fact]
    public void A_failed_check_makes_the_Verify_chip_red_with_the_end_of_the_output_and_verified_wins_over_it()
    {
        var chips = PipelineLiveSteps.VerifyChips(["deployed:dev", "verify-failed:dev"], true, DevOnly);
        Assert.Equal(["dev:problem"], chips.Select(c => $"{c.Name}:{c.State}"));

        var stages = PipelineLiveSteps.WithVerifyFailures([new PipelineStage("Verify", null, chips, PipelineDisplaySteps.Verify)], new Dictionary<string, string> { ["dev"] = "Check dev failed (exit code 3).\nboom" });
        Assert.Equal("Check dev failed (exit code 3).\nboom", Assert.Single(Assert.Single(stages).SubSteps).Note);

        Assert.Equal(["dev:done"], PipelineLiveSteps.VerifyChips(["verify-failed:dev", PipelineSteps.VerifiedDev], false, DevOnly).Select(c => $"{c.Name}:{c.State}"));
    }

    [Fact]
    public void Spec_and_Verify_are_listed_only_when_the_pipeline_runs_them()
    {
        Assert.Equal(["intake", "build", "approve", "merge", "done"], None.VisibleSteps(specApplies: true));
        Assert.Equal(["intake", "build", "approve", "merge", "verify", "done"], DevOnly.VisibleSteps(specApplies: false));
        Assert.Contains("spec", DevOnly.VisibleSteps(specApplies: true));
    }

    [Fact]
    public void The_card_of_a_simple_pipeline_carries_visible_steps_without_Spec_and_Verify_and_stages_that_match_them()
    {
        var entry = new WorkItemListEntry("7", "T", null, "Active", null, null, null, false, null, []);

        var card = PipelineSteps.CardOf(entry, false, shape: None, specApplies: true);

        Assert.Equal(["intake", "build", "approve", "merge", "done"], card.VisibleSteps);
        Assert.Equal(card.VisibleSteps, card.Stages!.Select(s => s.Id));
    }

    [Fact]
    public void Task_1010_the_card_marks_the_dots_of_steps_the_pipeline_does_not_run_as_hidden_and_sends_them_that_way()
    {
        var entry = new WorkItemListEntry("7", "T", null, "Active", null, null, null, false, null, []);

        var card = PipelineSteps.CardOf(entry, false, shape: None, specApplies: true);

        Assert.Equal(["spec", "verify"], card.Dots.Where(d => d.Hidden).Select(d => d.Id));
        Assert.Equal(card.VisibleSteps, card.Dots.Where(d => !d.Hidden).Select(d => d.Id));
        var json = System.Text.Json.JsonSerializer.Serialize(card, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Contains("\"hidden\":true", json);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(json, "\"hidden\":").Count);
    }

    [Fact]
    public void A_card_of_a_project_with_no_environments_has_no_Verify_stage_and_Verify_is_never_current()
    {
        var input = new PipelineInput(TriageLabel: "agent-ready", HasRun: true, RunOutcome: "published", GateVerdict: "passed", HumanDecision: "merged");
        var dots = PipelineSteps.Dots(input, None);

        Assert.Equal("done", State(dots, "merge"));
        Assert.NotEqual("current", State(dots, "verify"));
        Assert.False(PipelineSteps.ActionDue(dots).Due);
        Assert.DoesNotContain(PipelineSteps.Stages(dots, [], None, None.VisibleSteps(true)), s => s.Id is "verify" or "spec");
    }

    [Fact]
    public void Verify_lists_only_the_configured_environments_and_dev_alone_finishes_it()
    {
        var verify = PipelineLiveSteps.VerifyChips([PipelineSteps.VerifiedDev], false, DevOnly);
        Assert.Equal(["dev:done"], verify.Select(c => $"{c.Name}:{c.State}"));

        var input = new PipelineInput(TriageLabel: "agent-ready", HasRun: true, RunOutcome: "published", GateVerdict: "passed", HumanDecision: "merged", Labels: [PipelineSteps.VerifiedDev]);
        var dots = PipelineSteps.Dots(input, DevOnly);
        Assert.Equal("done", State(dots, "verify"));
        Assert.Equal("done", State(dots, "done"));
    }

    [Fact]
    public void A_closed_task_the_pool_worked_on_but_never_merged_has_no_green_step()
    {
        // The last run ended "notready"; the stored steps show that the pool worked on it.
        var input = new PipelineInput(TrackerState: "Closed", TriageLabel: "agent-ready", HasRun: true, RunOutcome: "notready", HasHistory: true);
        var dots = PipelineSteps.Dots(input, None);

        Assert.All(dots, d => Assert.Equal("skipped", d.State));
        var status = PipelineSteps.StatusOf(input, dots)!;
        Assert.Equal("Closed", status.Text);
        Assert.Null(status.Pill);
        Assert.False(PipelineSteps.IsOutsideAutopilot(input));
    }

    [Fact]
    public void A_closed_task_whose_run_published_a_draft_was_merged_by_hand()
    {
        var input = new PipelineInput(TrackerState: "Closed", HasRun: true, RunOutcome: "published", GateVerdict: "passed", HasHistory: true);
        var dots = PipelineSteps.Dots(input, None);

        Assert.Equal("done", State(dots, "merge"));
        Assert.Equal("Done · merged", PipelineSteps.StatusOf(input, dots)!.Text);
    }

    [Fact]
    public void A_closed_task_nothing_ran_for_says_closed_and_claims_nothing()
    {
        var input = new PipelineInput(TrackerState: "Closed");
        var dots = PipelineSteps.Dots(input, None);

        Assert.All(dots, d => Assert.Equal("skipped", d.State));
        Assert.Equal("Closed", PipelineSteps.StatusOf(input, dots)!.Text);
    }

    [Fact]
    public void Build_of_the_full_pipeline_is_Red_test_Fix_Green_test_and_a_later_round_is_Fix_and_Green_test()
    {
        var full = new PipelineShape(true, false, false, false, false, false);
        Assert.Equal(["Red test", "Fix", "Green test", "Review"], PipelineLiveSteps.DefaultsOf("build", full, false));
        Assert.Equal(["Code", "Review"], PipelineLiveSteps.DefaultsOf("build", None, false));

        var stages = PipelineLiveSteps.StagesOf([
            Run(1, AgentRunRoles.RedTest, 0),
            Run(2, AgentRunRoles.Builder, 2, round: 1),
            Run(3, AgentRunRoles.GreenTest, 4),
            Run(4, AgentRunRoles.Reviewer, 6, round: 1),
            Run(5, AgentRunRoles.Builder, 8, round: 2),
            Run(6, AgentRunRoles.GreenTest, 10),
            Run(7, AgentRunRoles.Reviewer, 12, round: 2),
        ], null, shape: full);

        var build = stages.Single(s => s.Id == "build").SubSteps;
        Assert.Equal(["Red test", "Fix", "Green test", "Review", "Fix", "Green test", "Review"], build.Select(c => c.Name));
        Assert.Equal([1, 1, 1, 1, 2, 2, 2], build.Select(c => c.Round));
        // #495: the fix round the reviewer asked for is shown between the review rounds, each round with its verdict.
        Assert.Equal([null, null, null, 1, 1, 1, 2], build.Select(c => c.Group));
        Assert.Equal(["Changes asked", "Approved"], build.Where(c => c.Name == "Review").Select(c => c.Verdict));
        Assert.Equal("Fix round", build[4].Label);
    }

    [Fact]
    public void A_skipped_red_test_makes_the_implementer_step_Code()
    {
        var skipped = new AgentRunRecord(1, "7", "run-1", AgentRunRoles.RedTest, null, 1, T0, T0, null, TokenUsage.Zero, null, null, "nothing testable");
        var stages = PipelineLiveSteps.StagesOf([skipped, Run(2, AgentRunRoles.Builder, 2, round: 1)], null, shape: new PipelineShape(true, false, false, false, false, false));

        Assert.Equal(["Red test:off", "Code:done", "Review:pending"], stages.Single(s => s.Id == "build").SubSteps.Select(c => $"{c.Name}:{c.State}"));
    }

    [Fact]
    public void Approve_and_Merge_name_the_checks_the_pipeline_runs()
    {
        var full = new PipelineShape(true, false, false, false, false, false);
        Assert.Equal(["Builds", "Tests pass", "Scope", "Security", "Evidence"], PipelineLiveSteps.DefaultsOf("approve", full, false));
        Assert.Equal(["Builds", "Tests pass", "Scope", "Evidence"], PipelineLiveSteps.DefaultsOf("approve", None, false));
        Assert.Equal(["Pool branch", "Recheck", "Merged"], PipelineLiveSteps.DefaultsOf("merge", full, true));
        Assert.Equal(["Pool branch", "Merged"], PipelineLiveSteps.DefaultsOf("merge", None, true));
        Assert.Equal(["Draft PR", "PR review", "Merged"], PipelineLiveSteps.DefaultsOf("merge", None, false));
    }

    [Fact]
    public void Spec_is_one_sub_step_when_it_ran_and_no_stage_when_it_did_not()
    {
        var skipped = new AgentRunRecord(2, "7", "run-1", AgentRunRoles.Spec, null, 1, T0, T0, null, TokenUsage.Zero, null, null, "not a UI task");
        var ran = PipelineLiveSteps.StagesOf([Run(1, AgentRunRoles.Spec, 0), skipped], null).Single(s => s.Id == "spec");
        Assert.Equal(["Spec:done"], ran.SubSteps.Select(c => $"{c.Name}:{c.State}"));
        Assert.Equal("done", ran.State);

        Assert.DoesNotContain(PipelineLiveSteps.StagesOf([skipped], null), s => s.Id == "spec");
        Assert.DoesNotContain(PipelineLiveSteps.StagesOf([], null, specApplies: false), s => s.Id == "spec");
    }

    [Fact]
    public void Review_chips_carry_their_round_even_when_the_run_stores_none()
    {
        var stages = PipelineLiveSteps.StagesOf([
            Run(1, AgentRunRoles.Builder, 0),
            Run(2, AgentRunRoles.Reviewer, 2),
            Run(3, AgentRunRoles.Builder, 4),
            Run(4, AgentRunRoles.Reviewer, 6, ok: null),
        ], null);

        var build = stages.Single(s => s.Id == "build").SubSteps;
        Assert.Equal([1, 2], build.Where(c => c.Name == "Review").Select(c => c.Round));
        Assert.Equal([1, 2], build.Where(c => c.Name == "Code").Select(c => c.Round));
    }

    [Fact]
    public void A_closed_task_whose_gate_rejected_its_run_has_no_green_step()
    {
        // A run that reached the gate (outcome rejected) and no stored steps, as older runs of some projects are.
        var input = new PipelineInput(TrackerState: "Closed", TriageLabel: "agent-ready", HasRun: true, RunOutcome: "rejected", GateVerdict: "rejected");
        var dots = PipelineSteps.Dots(input, None);

        Assert.All(dots, d => Assert.Equal("skipped", d.State));
        Assert.Equal("Closed", PipelineSteps.StatusOf(input, dots)!.Text);
    }

    [Fact]
    public void A_task_that_ran_before_the_project_went_full_shows_as_a_simple_run()
    {
        var full = new PipelineShape(true, true, false, false, false, false);

        // Built with no Red test on record: simple. A skipped Red test on record, or none yet built: full.
        Assert.False(full.ForTask([AgentRunRoles.Triage, AgentRunRoles.Builder, AgentRunRoles.Reviewer]).Full);
        Assert.True(full.ForTask([AgentRunRoles.Triage, AgentRunRoles.RedTest, AgentRunRoles.Builder]).Full);
        Assert.True(full.ForTask([AgentRunRoles.Triage]).Full);
        Assert.False(None.ForTask([AgentRunRoles.Builder]).Full);
    }

    [Fact]
    public void An_old_two_round_task_shows_Code_with_rounds_and_a_single_Spec_chip()
    {
        // The stored sequence of an older simple task: a skipped and a finished Spec, two rounds, a gate and a draft pull request.
        var skipped = new AgentRunRecord(1, "7", "run-1", AgentRunRoles.Spec, null, 1, T0, T0, null, TokenUsage.Zero, null, null, "not a UI task");
        var stages = PipelineLiveSteps.StagesOf([
            skipped,
            Run(2, AgentRunRoles.Builder, 1, round: 1),
            Run(3, AgentRunRoles.Reviewer, 3, round: 1),
            Run(4, AgentRunRoles.Builder, 5, round: 2),
            Run(5, AgentRunRoles.Reviewer, 7, round: 2),
            Run(6, AgentRunRoles.Approve, 9),
            Run(7, AgentRunRoles.DraftPr, 10),
        ], null, shape: None.ForTask([AgentRunRoles.Builder]));

        Assert.DoesNotContain(stages, s => s.Id == "spec");
        Assert.Equal(["Code:1", "Review:1", "Code:2", "Review:2"], stages.Single(s => s.Id == "build").SubSteps.Select(c => $"{c.Name}:{c.Round}"));
        Assert.Equal(["Builds", "Tests pass", "Scope", "Evidence"], stages.Single(s => s.Id == "approve").SubSteps.Select(c => c.Name));
        Assert.Equal(["Draft PR", "PR review", "Merged"], stages.Single(s => s.Id == "merge").SubSteps.Select(c => c.Name));
    }

    [Fact]
    public void A_done_stage_shows_its_pending_chips_as_done()
    {
        var dots = PipelineSteps.Dots(new PipelineInput(TriageLabel: "agent-ready", HasRun: true, RunOutcome: "published", GateVerdict: "passed", HumanDecision: "merged"), None);
        var stages = PipelineSteps.WithDots(PipelineLiveSteps.StagesOf([], null, shape: None), dots);

        Assert.All(stages.Single(s => s.Id == "merge").SubSteps, c => Assert.Equal("done", c.State));
        Assert.All(stages.Single(s => s.Id == "approve").SubSteps, c => Assert.Equal("done", c.State));
    }
}
