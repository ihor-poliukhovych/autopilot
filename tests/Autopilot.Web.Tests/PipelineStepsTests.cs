using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

public sealed class PipelineStepsTests
{
    private static string[] States(PipelineInput i) => PipelineSteps.Dots(i).Select(d => d.State).ToArray();

    private static readonly string[] Names = ["Triage", "Spec", "Build", "Gate", "Merge", "Verify", "Done"];

    private static string StateOf(IReadOnlyList<PipelineDot> dots, string id) => dots.Single(d => d.Id == id).State;

    [Fact]
    public void There_are_seven_dots_in_order()
    {
        Assert.Equal(Names, PipelineSteps.Dots(new PipelineInput()).Select(d => d.Step).ToArray());
        Assert.Equal(Names, PipelineSteps.Steps);
    }

    [Fact]
    public void Item_with_no_run_and_no_triage_is_outside_autopilot_and_starts_at_Triage()
    {
        var input = new PipelineInput(TrackerState: "Open");
        Assert.True(PipelineSteps.IsOutsideAutopilot(input));
        Assert.Equal(["current", "pending", "pending", "pending", "pending", "pending", "pending"], States(input));
    }

    [Fact]
    public void Triaged_ready_item_waits_to_be_built()
    {
        var input = new PipelineInput(TriageLabel: "agent-ready", InPool: true);
        Assert.False(PipelineSteps.IsOutsideAutopilot(input));
        Assert.Equal(["done", "pending", "current", "pending", "pending", "pending", "pending"], States(input));
    }

    [Fact]
    public void Needs_human_triage_is_a_problem_on_Triage_with_an_action()
    {
        var dots = PipelineSteps.Dots(new PipelineInput(TriageLabel: "needs-human"));
        Assert.Equal("problem", StateOf(dots, "intake"));
        Assert.Equal((true, "Answer"), PipelineSteps.ActionDue(dots));
    }

    [Fact]
    public void Running_job_makes_Build_current_and_passes_Spec()
    {
        var dots = PipelineSteps.Dots(new PipelineInput(TriageLabel: "agent-ready", JobActive: true));
        Assert.Equal("done", StateOf(dots, "spec"));
        Assert.Equal("current", StateOf(dots, "build"));
        Assert.Equal("pending", StateOf(dots, "approve"));
        Assert.False(PipelineSteps.ActionDue(dots).Due);
    }

    [Fact]
    public void Gate_rejected_run_is_a_problem_on_Approve_not_on_Build()
    {
        var dots = PipelineSteps.Dots(new PipelineInput(TriageLabel: "agent-ready", HasRun: true, GateVerdict: "rejected"));
        Assert.Equal("done", StateOf(dots, "build"));
        Assert.Equal("problem", StateOf(dots, "approve"));
        Assert.Equal((true, "Review"), PipelineSteps.ActionDue(dots));
    }

    [Fact]
    public void Draft_waiting_for_a_person_passes_the_Gate_and_makes_Merge_current_with_an_action()
    {
        var dots = PipelineSteps.Dots(new PipelineInput(TriageLabel: "agent-ready", HasRun: true, RunOutcome: "published", GateVerdict: "passed"));
        Assert.Equal(["done", "done", "done", "done", "current", "pending", "pending"], dots.Select(d => d.State).ToArray());
        Assert.Equal((true, "Review draft"), PipelineSteps.ActionDue(dots));
    }

    [Fact]
    public void Verify_asks_to_verify_on_dev_and_then_in_prod()
    {
        var merged = new PipelineInput(TriageLabel: "agent-ready", HasRun: true, HumanDecision: "merged");
        Assert.Equal((true, "Verify on dev"), PipelineSteps.ActionDue(PipelineSteps.Dots(merged), []));
        var dev = merged with { Labels = ["Verified:Dev"] };
        Assert.Equal((true, "Verify in prod"), PipelineSteps.ActionDue(PipelineSteps.Dots(dev), dev.Labels));
        var prod = merged with { Labels = ["verified:prod"] };
        Assert.Equal((false, null), PipelineSteps.ActionDue(PipelineSteps.Dots(prod), prod.Labels));
    }

    /// <summary>The state of each step in a situation that puts it there: every step uses the same set of states.</summary>
    [Theory]
    [InlineData("intake", "current", null, false, null, null, null)]
    [InlineData("intake", "done", "agent-ready", false, null, null, null)]
    [InlineData("intake", "current", null, true, "notready", null, null)]
    [InlineData("intake", "problem", "needs-human", false, null, null, null)]
    [InlineData("spec", "pending", "agent-ready", false, null, null, null)]
    [InlineData("spec", "done", "agent-ready", true, "published", "passed", null)]
    [InlineData("build", "pending", null, false, null, null, null)]
    [InlineData("build", "problem", "agent-ready", true, "failed", null, null)]
    [InlineData("build", "done", "agent-ready", true, "published", "passed", null)]
    [InlineData("approve", "pending", "agent-ready", false, null, null, null)]
    [InlineData("approve", "problem", "agent-ready", true, "rejected", "rejected", null)]
    [InlineData("approve", "done", "agent-ready", true, "published", "passed", null)]
    [InlineData("merge", "current", "agent-ready", true, "published", "passed", null)]
    [InlineData("merge", "problem", "agent-ready", true, "published", "passed", "rejected")]
    [InlineData("merge", "done", "agent-ready", true, "published", "passed", "merged")]
    [InlineData("verify", "pending", "agent-ready", true, "published", "passed", null)]
    [InlineData("verify", "current", "agent-ready", true, "published", "passed", "merged")]
    [InlineData("done", "pending", "agent-ready", true, "published", "passed", "merged")]
    public void Each_step_has_the_state_of_its_situation(string step, string state, string? triage, bool hasRun, string? outcome, string? gate, string? decision)
    {
        var dots = PipelineSteps.Dots(new PipelineInput(TriageLabel: triage, HasRun: hasRun, RunOutcome: outcome, GateVerdict: gate, HumanDecision: decision));
        Assert.Equal(state, StateOf(dots, step));
    }

    [Fact]
    public void A_usage_limit_pauses_Build_and_asks_for_nothing()
    {
        var dots = PipelineSteps.Dots(new PipelineInput(TriageLabel: "agent-ready", HasRun: true, RunOutcome: "failed", StoppedByUsageLimit: true));
        Assert.Equal("paused", StateOf(dots, "build"));
        Assert.False(PipelineSteps.ActionDue(dots).Due);
    }

    [Fact]
    public void Rejected_by_person_is_a_problem_on_Merge()
    {
        var dots = PipelineSteps.Dots(new PipelineInput(TriageLabel: "agent-ready", HasRun: true, RunOutcome: "published", GateVerdict: "passed", HumanDecision: "rejected"));
        Assert.Equal("problem", StateOf(dots, "merge"));
    }

    [Fact]
    public void Merged_run_makes_Verify_current()
    {
        var input = new PipelineInput(TriageLabel: "agent-ready", HasRun: true, RunOutcome: "published", GateVerdict: "passed", HumanDecision: "merged");
        Assert.Equal(["done", "done", "done", "done", "done", "current", "pending"], States(input));
    }

    [Fact]
    public void Label_verified_dev_passes_the_dev_sub_step_and_Verify_stays_current_for_prod()
    {
        var input = new PipelineInput(Labels: ["release:1.4", "Verified:Dev"], HasRun: true, HumanDecision: "merged", TriageLabel: "agent-ready");
        Assert.Equal(["done", "done", "done", "done", "done", "current", "pending"], States(input));
        var verify = PipelineSteps.Stages(PipelineSteps.Dots(input), input.Labels).Single(s => s.Id == "verify");
        Assert.Equal(["dev:done", "prod:current"], verify.SubSteps.Select(x => $"{x.Name}:{x.State}"));
    }

    [Fact]
    public void Label_verified_prod_completes_everything()
    {
        var input = new PipelineInput(Labels: ["verified:prod"], TriageLabel: "agent-ready", HasRun: true, HumanDecision: "merged");
        Assert.Equal(["done", "done", "done", "done", "done", "done", "done"], States(input));
    }

    [Fact]
    public void A_deployed_label_marks_the_chip_of_its_environment_until_it_is_verified()
    {
        var at = new DateTimeOffset(2026, 12, 13, 10, 15, 0, TimeSpan.Zero);
        var history = new[]
        {
            new Autopilot.Core.Tasks.TaskHistoryEntry(1, 5, "deployed", "Deployed on dev as abc1234.", "abc1234def5678", at, false),
            new Autopilot.Core.Tasks.TaskHistoryEntry(2, 5, "deployed", "Deployed on prod as 9999999.", "9999999aaaa", at, false),
        };
        var chips = PipelineLiveSteps.VerifyChips(["deployed:dev", "deployed:prod", "verified:dev"], due: true, PipelineShape.Legacy, history);

        Assert.Null(chips[0].Note);
        Assert.Equal("deployed 9999999", chips[1].Note);
        Assert.Equal(at.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), chips[1].Time);
        Assert.Equal("deployed abc1234", PipelineLiveSteps.VerifyChips(["deployed:dev"], due: true, PipelineShape.Legacy, history)[0].Note);
        Assert.Null(PipelineLiveSteps.VerifyChips([], due: true, PipelineShape.Legacy)[0].Note);

        // A deployed task that waits in Verify keeps its dev chip current when the card's Verify dot is current.
        var verify = PipelineLiveSteps.StagesOf([], null, ["deployed:dev"], verifyDue: true, history: history).Single(s => s.Id == Autopilot.Core.Pipeline.PipelineDisplaySteps.Verify);
        Assert.Equal(DotState.Current, verify.SubSteps[0].State);
        Assert.Equal("deployed abc1234", verify.SubSteps[0].Note);
    }

    [Fact]
    public void Verified_label_on_an_outside_item_implies_it_was_merged()
    {
        var input = new PipelineInput(Labels: ["verified:dev"]);
        Assert.Equal("done", States(input)[4]);
        Assert.Equal("current", States(input)[5]);
        Assert.True(PipelineSteps.IsOutsideAutopilot(input));
    }

    [Fact]
    public void Done_is_green_on_a_closed_item_only_with_a_known_merge()
    {
        Assert.Equal("done", States(new PipelineInput(TrackerState: "Closed", HumanDecision: "merged"))[6]);
        Assert.Equal("skipped", States(new PipelineInput(TrackerState: "Closed"))[6]);
        Assert.Equal("pending", States(new PipelineInput(TrackerState: "Active"))[6]);
    }

    [Theory]
    [InlineData("Resolved")]
    [InlineData(" closed ")]
    [InlineData("Removed")]
    public void A_finished_tracker_state_on_an_item_autopilot_never_ran_claims_no_step_and_asks_for_nothing(string state)
    {
        var input = new PipelineInput(TrackerState: state);
        var dots = PipelineSteps.Dots(input);

        Assert.All(dots, d => Assert.Equal("skipped", d.State));
        Assert.False(PipelineSteps.ActionDue(dots).Due);
        Assert.Null(PipelineSteps.ActionDue(dots).Label);
        Assert.True(PipelineSteps.IsOutsideAutopilot(input));
        var status = PipelineSteps.StatusOf(input, dots)!;
        Assert.Equal(state.Trim() == "closed" ? "Closed" : $"Finished outside Autopilot (state {state.Trim()})", status.Text);
        Assert.Equal(StatusTone.Idle, status.Tone);
        Assert.Null(status.Pill);
    }

    [Fact]
    public void A_finished_tracker_state_hides_an_old_triage_question_of_an_item_that_never_ran()
    {
        var dots = PipelineSteps.Dots(new PipelineInput(TrackerState: "Resolved", TriageLabel: "needs-human"));

        Assert.Equal("skipped", dots[1].State);
        Assert.False(PipelineSteps.ActionDue(dots).Due);
    }

    [Fact]
    public void Card_of_a_never_run_item_in_a_finished_state_has_no_verify_action()
    {
        var entry = new WorkItemListEntry("7", "T", null, "Resolved", null, null, null, false, null, []);

        var card = PipelineSteps.CardOf(entry, false);

        Assert.False(card.ActionDue);
        Assert.Null(card.ActionLabel);
        Assert.DoesNotContain(card.Dots, d => d.State == "current");
        Assert.StartsWith("Finished outside Autopilot", card.Status!.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_finished_tracker_state_on_an_item_autopilot_ran_still_counts_as_merged()
    {
        var input = new PipelineInput(TrackerState: "Closed", TriageLabel: "agent-ready", HasRun: true, RunOutcome: "published", GateVerdict: "passed");
        var dots = PipelineSteps.Dots(input);

        Assert.Equal(["done", "done", "done", "done", "done", "done", "done"], dots.Select(d => d.State).ToArray());
        Assert.Equal("Done · merged", PipelineSteps.StatusOf(input, dots)!.Text);
    }

    [Fact]
    public void A_closed_task_with_a_released_event_is_merged_and_says_so_on_the_card_and_the_stepper()
    {
        var input = new PipelineInput(TrackerState: "Closed", TriageLabel: "agent-ready", HasRun: true, RunOutcome: "notready", HasHistory: true, Released: true);
        var dots = PipelineSteps.Dots(input);

        Assert.All(dots, d => Assert.Equal("done", d.State));
        Assert.All(PipelineSteps.Stages(dots), s => Assert.Equal("done", s.State));
        var status = PipelineSteps.StatusOf(input, dots)!;
        Assert.Equal("Done · merged", status.Text);
        Assert.Equal(StatusTone.Ok, status.Tone);
        // Open, the same event proves nothing.
        Assert.NotEqual("done", PipelineSteps.Dots(input with { TrackerState = "Active" })[4].State);
    }

    [Theory]
    [InlineData(true, false, "Closed")]
    [InlineData(false, false, "Closed")]
    [InlineData(true, true, "Group, all tasks closed")]
    public void A_closed_task_without_proof_of_a_merge_says_what_it_is_and_never_waits(bool worked, bool group, string text)
    {
        var input = new PipelineInput(TrackerState: "Closed", HasRun: worked, RunOutcome: worked ? "notready" : null, HasHistory: worked, IsGroup: group);
        var dots = PipelineSteps.Dots(input);

        Assert.Equal(text, PipelineSteps.StatusOf(input, dots)!.Text);
        Assert.All(dots, d => Assert.Equal("skipped", d.State)); // no green dot, Done included
        Assert.DoesNotContain("Closed without merge", text, StringComparison.Ordinal);
        Assert.All(PipelineSteps.Stages(dots).Where(s => s.State == "skipped"), s => Assert.All(s.SubSteps, c => Assert.Equal("skipped", c.State)));
    }

    [Fact]
    public void A_state_outside_the_finished_list_changes_no_step()
    {
        Assert.Equal(States(new PipelineInput(TrackerState: "Active")), States(new PipelineInput(TrackerState: "Accepted")));
        Assert.Equal("current", States(new PipelineInput(TrackerState: "Accepted"))[0]);
    }

    [Fact]
    public void Release_comes_from_the_release_label()
    {
        Assert.Equal("1.4", PipelineSteps.ReleaseOf(["P1", "release:1.4"]));
        Assert.Null(PipelineSteps.ReleaseOf(["P1"]));
        Assert.Null(PipelineSteps.ReleaseOf(null));
    }

    [Fact]
    public void Stages_list_seven_nodes_with_the_sub_steps_of_each()
    {
        var stages = PipelineSteps.Stages(PipelineSteps.Dots(new PipelineInput(TriageLabel: "agent-ready", InPool: true)));
        Assert.Equal(Names, stages.Select(s => s.Step).ToArray());
        // Our own pipeline's steps (task 452); Verify has its two sub-steps, dev and prod.
        Assert.Equal([0, 1, 2, 4, 3, 2, 0], stages.Select(s => s.SubSteps.Count).ToArray());
        Assert.Empty(stages[0].SubSteps);
        Assert.Equal(["Code", "Review"], stages[2].SubSteps.Select(x => x.Name).ToArray());
        Assert.Equal(["Builds", "Tests pass", "Scope", "Evidence"], stages[3].SubSteps.Select(x => x.Name).ToArray());
        Assert.Equal(["Draft PR", "PR review", "Merged"], stages[4].SubSteps.Select(x => x.Name).ToArray());
        Assert.Equal(["dev", "prod"], stages[5].SubSteps.Select(x => x.Name).ToArray());
        Assert.Equal(["done", "pending", "current", "pending", "pending", "pending", "pending"], stages.Select(s => s.State!).ToArray());
    }

    [Fact]
    public void Stages_with_no_data_are_all_pending()
    {
        var stages = PipelineSteps.Stages([]);
        Assert.Equal(7, stages.Count);
        Assert.All(stages, s => Assert.Equal("pending", s.State));
        Assert.All(stages.SelectMany(s => s.SubSteps), x => Assert.Equal("pending", x.State));
    }

    [Theory]
    [InlineData(true, "Draft waits for you", "Review draft", "A draft is waiting for a person.")]
    [InlineData(false, "PR waits for you", "Review PR", "A PR is waiting for a person.")]
    public void A_pull_request_that_waits_is_called_a_draft_only_when_publisher_draft_is_true(bool draft, string text, string label, string message)
    {
        var run = new RunRecord(1, "p", "7", null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "published", "passed", false, false, null, null, "b", "A draft is waiting for a person.");
        var entry = new WorkItemListEntry("7", "T", null, "Active", null, new TriageSummary("agent-ready", "low", "", DateTimeOffset.UnixEpoch, false), run, false, null, ["agent-ready"]);
        var shape = PipelineShape.Legacy with { DraftPr = draft };

        var card = PipelineSteps.CardOf(entry, false, shape: shape);

        Assert.Equal(label, card.ActionLabel);
        Assert.Equal(text, card.Status!.Text);
        Assert.Equal(label, card.Status.Pill);
        Assert.Equal(message, card.Detail!.Note);
        Assert.Equal(message, card.Detail.Log!.SelectMany(g => g.Lines).Single(l => l.Step == "Build").Message);
    }

    [Fact]
    public void A_task_that_runs_again_does_not_keep_the_last_activity_of_the_run_before()
    {
        var meta = new List<PipelineMetaPart> { new("Active"), new("2 events"), new("last activity 2026-12-13 09:00 UTC") };
        var detail = new PipelineDetail(meta, "–", "–");
        var slot = new Autopilot.Core.Pool.PoolSlot("7", "running", null, new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));

        Assert.Equal(["Active", "2 events", "running since 2026-12-13 10:00 UTC"], PipelineSteps.WhileRunning(detail, slot)!.Meta.Select(m => m.Text));
        Assert.Equal(["Active", "2 events"], PipelineSteps.WhileRunning(detail, null)!.Meta.Select(m => m.Text));
    }

    [Fact]
    public void Card_of_an_entry_carries_dots_flag_release_and_action()
    {
        var entry = new WorkItemListEntry("7", "T", null, "Active", null, null, null, false, null, ["release:2.0"]);
        var card = PipelineSteps.CardOf(entry, false);
        Assert.True(card.OutsideAutopilot);
        Assert.Equal("2.0", card.Release);
        Assert.False(card.ActionDue);
        Assert.Equal(7, card.Dots.Count);
        Assert.NotNull(card.Stages);
        Assert.Equal(card.Dots.Select(d => d.State), card.Stages!.Select(s => s.State));
        Assert.Equal([0, 1, 2, 4, 3, 2, 0], card.Stages!.Select(s => s.SubSteps.Count));
        Assert.NotNull(card.Detail);
    }

    [Fact]
    public void Detail_with_no_data_has_an_empty_meta_line_and_dashes()
    {
        var detail = PipelineSteps.DetailOf(new WorkItemListEntry("7", "T", null, null, null, null, null, false, null), 0);
        Assert.Empty(detail.Meta);
        Assert.Equal("–", detail.Result);
        Assert.Equal("–", detail.Note);
    }

    [Fact]
    public void Detail_meta_lists_state_assignee_link_events_and_last_activity_and_skips_the_rest()
    {
        var run = new RunRecord(1, "p", "7", null, DateTimeOffset.Parse("2026-01-02T10:00:00Z"), DateTimeOffset.Parse("2026-01-02T10:05:00Z"),
            "succeeded", "passed", false, true, HumanDecision.Merged, null, null, "all good");
        var triage = new TriageSummary("agent-ready", "low", "Small and clear", DateTimeOffset.UtcNow, false);
        var detail = PipelineSteps.DetailOf(new WorkItemListEntry("7", "T", "http://x/7", "Active", null, triage, run, false, null), 2);
        Assert.Equal(["Active", "Open task", "2 events", "last activity 2026-01-02 10:05 UTC"], detail.Meta.Select(m => m.Text));
        Assert.Equal("http://x/7", detail.Meta[1].Href);
        Assert.Equal("succeeded · gate passed · person merged", detail.Result);
        Assert.Equal("Small and clear", detail.Note);
    }

    [Fact]
    public void Detail_meta_shows_the_budget_the_task_used_when_given()
    {
        var detail = PipelineSteps.DetailOf(new WorkItemListEntry("7", "T", null, "Active", null, null, null, false, null), 0, "3 of 8 runs, 5 of 24 hours");
        Assert.Equal(["Active", "budget 3 of 8 runs, 5 of 24 hours"], detail.Meta.Select(m => m.Text));
        Assert.Equal(["Active"], PipelineSteps.DetailOf(new WorkItemListEntry("7", "T", null, "Active", null, null, null, false, null), 0).Meta.Select(m => m.Text));
    }

    static WorkItemListEntry Entry(RunRecord? run) => new("7", "T", null, null, null, null, run, false, null);
    static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-01-02T10:00:00Z");

    [Fact]
    public void Log_is_empty_without_a_run()
    {
        Assert.Empty(PipelineSteps.LogOf(Entry(null)));
        Assert.Empty(PipelineSteps.DetailOf(Entry(null), 0).Log!);
    }

    [Fact]
    public void Log_of_a_gate_rejected_run_has_outcome_and_gate_lines_and_no_merge_group()
    {
        var run = new RunRecord(1, "p", "7", null, T0, T0.AddMinutes(5), "succeeded", "rejected", false, false, null, null, null, "tests weak");
        var log = PipelineSteps.LogOf(Entry(run));
        Assert.Equal(["Build", "Gate"], log.Select(g => g.Stage));
        var g = log[0];
        Assert.Equal("2026-01-02 10:00:00 UTC", g.From);
        Assert.Equal("2026-01-02 10:05:00 UTC", g.To);
        var line = Assert.Single(g.Lines);
        Assert.Equal("succeeded", line.State);
        Assert.Equal("tests weak", line.Message);
        Assert.Equal("rejected", Assert.Single(log[1].Lines).State);
        Assert.All(log.SelectMany(x => x.Lines), l => Assert.Null(l.Href));
    }

    [Fact]
    public void Log_of_a_passed_run_with_a_merged_decision_has_a_merge_group()
    {
        var run = new RunRecord(1, "p", "7", null, T0, T0.AddMinutes(5), "succeeded", "passed", false, true, HumanDecision.Merged, T0.AddHours(1), null, null);
        var log = PipelineSteps.LogOf(Entry(run));
        Assert.Equal(["Build", "Gate", "Merge"], log.Select(g => g.Stage));
        var line = Assert.Single(log[2].Lines);
        Assert.Equal("merged", line.State);
        Assert.Equal("2026-01-02 11:00:00 UTC", line.Time);
        Assert.Null(log[0].Lines[0].Message);
    }

    [Fact]
    public void Log_of_a_failed_run_with_no_gate_verdict_has_only_the_outcome_line()
    {
        var run = new RunRecord(1, "p", "7", null, T0, T0.AddMinutes(1), "failed", null, false, false, null, null, null, "build broke");
        var g = Assert.Single(PipelineSteps.LogOf(Entry(run)));
        var line = Assert.Single(g.Lines);
        Assert.Equal("failed", line.State);
        Assert.Equal("build broke", line.Message);
    }

    [Fact]
    public void Detail_json_carries_the_log_under_the_key_log()
    {
        var run = new RunRecord(1, "p", "7", null, T0, T0.AddMinutes(5), "succeeded", "passed", false, true, HumanDecision.Merged, T0.AddHours(1), null, null);
        var json = System.Text.Json.JsonSerializer.Serialize(PipelineSteps.DetailOf(Entry(run), 0), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var log = doc.RootElement.GetProperty("log");
        Assert.Equal("Build", log[0].GetProperty("stage").GetString());
        Assert.Equal("succeeded", log[0].GetProperty("lines")[0].GetProperty("state").GetString());
        Assert.Equal("Merge", log[2].GetProperty("stage").GetString());
        Assert.True(log[0].TryGetProperty("from", out _));
        Assert.True(log[0].TryGetProperty("to", out _));
    }

    [Fact]
    public void Log_block_renders_only_with_data()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "src", "Autopilot.Web", "wwwroot", "js", "pipeline.js")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        var pipeline = new Uri(Path.Combine(dir!, "src", "Autopilot.Web", "wwwroot", "js", "pipeline.js")).AbsoluteUri;
        var script = """
            class Node { }
            class El extends Node {
              constructor(tag) { super(); this.tag = tag; this.kids = []; this.attrs = {}; this.className = ''; this.style = {}; }
              setAttribute(k, v) { this.attrs[k] = v; }
              addEventListener() { }
              append(...c) { this.kids.push(...c); }
              replaceChildren() { this.kids = []; }
              text() { return this.kids.map(k => typeof k === 'string' ? k : k.text()).join(''); }
            }
            globalThis.Node = Node;
            globalThis.document = { createElement: t => new El(t), createTextNode: s => String(s), getElementById: () => null };
            const { logBlock } = await import(process.argv[2]);
            const data = [
              { stage: 'Build', from: 'A', to: 'B', lines: [{ time: 'A', actor: 'agent', step: 'Build',state: 'succeeded', message: 'ok' }] },
              { stage: 'Merge', from: 'C', to: 'C', lines: [] },
            ];
            const full = logBlock(data);
            const out = {
              empty: logBlock([]) === null, nul: logBlock(null) === null, undef: logBlock(undefined) === null,
              onlyEmptyGroups: logBlock([{ stage: 'Merge', lines: [] }]) === null,
              present: full !== null && full.attrs['data-part'] === 'log',
              groups: full.kids.length,
              heading: full.kids[0].kids[0].text(),
              // A succeeded line sits in the folded body of its fold row (task 674): group > log box > fold group > [button, body] > line.
              line: full.kids[0].kids[1].kids[0].kids[1].kids[0].text(),
              lineClass: full.kids[0].kids[1].kids[0].kids[1].kids[0].className,
            };
            console.log(JSON.stringify(out));
            """;
        var file = Path.Combine(Path.GetTempPath(), $"logblock-{Guid.NewGuid():N}.mjs");
        File.WriteAllText(file, script);
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, StandardOutputEncoding = System.Text.Encoding.UTF8 };
            psi.ArgumentList.Add(file);
            psi.ArgumentList.Add(pipeline);
            using var p = System.Diagnostics.Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEnd();
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit();
            Assert.True(p.ExitCode == 0, stderr);
            using var doc = System.Text.Json.JsonDocument.Parse(stdout);
            var r = doc.RootElement;
            Assert.True(r.GetProperty("empty").GetBoolean());
            Assert.True(r.GetProperty("nul").GetBoolean());
            Assert.True(r.GetProperty("undef").GetBoolean());
            Assert.True(r.GetProperty("onlyEmptyGroups").GetBoolean());
            Assert.True(r.GetProperty("present").GetBoolean());
            Assert.Equal(1, r.GetProperty("groups").GetInt32());
            Assert.Equal("Build A – B", r.GetProperty("heading").GetString());
            Assert.Equal("A agent Build succeeded ok",r.GetProperty("line").GetString());
            Assert.Contains("log-line", r.GetProperty("lineClass").GetString()); // the .log box around the lines sets the mono font (D-055)
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Detail_note_falls_back_to_the_run_message()
    {
        var run = new RunRecord(1, "p", "7", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "failed", null, false, false, null, null, null, "build broke");
        var detail = PipelineSteps.DetailOf(new WorkItemListEntry("7", "T", null, null, null, null, run, false, null), 1);
        Assert.Equal("build broke", detail.Note);
        Assert.Contains("1 event", detail.Meta.Select(m => m.Text));
    }

    // ----- Task 626: a draft exists only for a published run with a passed gate -----

    private static PipelineInput Run(string outcome, string? gate = null, bool inPool = false, string? park = null, string? message = null) =>
        new(TriageLabel: "agent-ready", HasRun: true, RunOutcome: outcome, GateVerdict: gate, InPool: inPool, ParkReason: park, RunMessage: message);

    [Fact]
    public void A_published_run_with_a_passed_gate_shows_Merge_current_with_Review_draft()
    {
        var input = Run("published", "passed");
        var dots = PipelineSteps.Dots(input);
        Assert.Equal("current", StateOf(dots, "merge"));
        Assert.Equal((true, "Review draft"), PipelineSteps.ActionDue(dots));
        var status = PipelineSteps.StatusOf(input, dots)!;
        Assert.Equal("Review draft", status.Pill);
        Assert.Equal(StatusTone.Wait, status.Tone);
    }

    [Theory]
    [InlineData("rejected", null, "build")]
    [InlineData("failed", null, "build")]
    [InlineData("rejected", "rejected", "approve")]
    [InlineData("published", null, "build")]
    public void A_run_that_made_no_draft_is_not_Review_draft(string outcome, string? gate, string failed)
    {
        var dots = PipelineSteps.Dots(Run(outcome, gate, message: "test command failed"));
        Assert.Equal("problem", StateOf(dots, failed));
        Assert.Equal("pending", StateOf(dots, "merge"));
        Assert.NotEqual("Review draft", PipelineSteps.ActionDue(dots).Label);
    }

    [Fact]
    public void A_harness_rejected_run_that_the_pool_will_retry_keeps_Build_current_and_says_so()
    {
        var input = Run("rejected", inPool: true, message: "no gate verdict");
        var dots = PipelineSteps.Dots(input);
        Assert.Equal("current", StateOf(dots, "build"));
        Assert.Equal("pending", StateOf(dots, "merge"));
        Assert.False(PipelineSteps.ActionDue(dots).Due);
        Assert.Equal("Rejected by the harness: no gate verdict. Will retry.", PipelineSteps.StatusOf(input, dots)!.Text);
    }

    [Fact]
    public void A_failed_run_says_where_it_failed_in_red()
    {
        var input = Run("failed", message: "Failed at slice 1: test command");
        var status = PipelineSteps.StatusOf(input, PipelineSteps.Dots(input))!;
        Assert.Equal("Failed: Failed at slice 1: test command", status.Text);
        Assert.Equal(StatusTone.Bad, status.Tone);
    }

    [Fact]
    public void A_gate_rejection_is_a_red_Gate_failed()
    {
        var input = Run("rejected", "rejected", message: "diff too large");
        var status = PipelineSteps.StatusOf(input, PipelineSteps.Dots(input))!;
        Assert.Equal("Rejected by the gate: diff too large", status.Text);
        Assert.Equal("Gate failed", status.Pill);
        Assert.Equal(StatusTone.Bad, status.Tone);
    }

    [Fact]
    public void A_parked_task_with_an_old_published_run_is_never_Review_draft()
    {
        var input = Run("published", "passed", park: "waits for #515");
        var dots = PipelineSteps.Dots(input);
        Assert.Equal("pending", StateOf(dots, "build"));
        Assert.Equal("pending", StateOf(dots, "merge"));
        Assert.False(PipelineSteps.ActionDue(dots).Due);
        var status = PipelineSteps.StatusOf(input, dots)!;
        Assert.Equal("Parked: waits for #515", status.Text);
        Assert.Equal(StatusTone.Idle, status.Tone);
    }

    [Fact]
    public void A_parked_task_whose_last_run_failed_is_red_and_says_parked()
    {
        var input = Run("failed", park: "depends on 515");
        var dots = PipelineSteps.Dots(input);
        Assert.Equal("problem", StateOf(dots, "build"));
        Assert.Equal("Parked: depends on 515", PipelineSteps.StatusOf(input, dots)!.Text);
        Assert.Equal(StatusTone.Bad, PipelineSteps.StatusOf(input, dots)!.Tone);
    }

    [Fact]
    public void A_cancelled_run_with_no_outcome_and_a_task_that_made_no_change_show_no_draft()
    {
        // No stored outcome (a cancelled run) and "not ready" (no change made) never count as a draft.
        Assert.NotEqual("current", StateOf(PipelineSteps.Dots(new PipelineInput(TriageLabel: "agent-ready", HasRun: true)), "merge"));
        Assert.NotEqual("current", StateOf(PipelineSteps.Dots(Run("notready")), "merge"));
    }

    // ----- Task 623: a merged task is Merged and green -----

    [Fact]
    public void A_task_the_pool_merged_is_Merged_in_the_done_colour_not_Review_draft()
    {
        var input = Run("published", "passed") with { MergedInto = "Merged into pool as 3f2a9c1." };
        var dots = PipelineSteps.Dots(input);
        Assert.Equal("done", StateOf(dots, "merge"));
        Assert.False(PipelineSteps.ActionDue(dots).Due || PipelineSteps.ActionDue(dots).Label == "Review draft");
        var status = PipelineSteps.StatusOf(input, dots)!;
        Assert.Equal("Merged", status.Pill);
        Assert.Equal("Merged into pool as 3f2a9c1", status.Text);
        Assert.Equal(StatusTone.Ok, status.Tone);
    }

    [Fact]
    public void A_merged_task_that_is_also_parked_stays_Merged()
    {
        var input = Run("published", "passed", park: "waits for #515") with { MergedInto = "Merged" };
        Assert.Equal("done", StateOf(PipelineSteps.Dots(input), "merge"));
    }

    [Fact]
    public void A_closed_task_reads_Done_in_the_done_colour()
    {
        var input = Run("published", "passed") with { TrackerState = "closed" };
        var status = PipelineSteps.StatusOf(input, PipelineSteps.Dots(input))!;
        Assert.Equal("Done · merged", status.Text);
        Assert.Equal(StatusTone.Ok, status.Tone);
    }

    [Fact]
    public void The_shared_outcome_list_makes_a_draft_only_for_published_with_a_passed_gate()
    {
        Assert.True(RunOutcomes.MadeDraft("Published", "passed"));
        Assert.False(RunOutcomes.MadeDraft("published", "rejected"));
        Assert.False(RunOutcomes.MadeDraft("published", null));
        Assert.All(RunOutcomes.NoDraft, o => Assert.False(RunOutcomes.MadeDraft(o, "passed")));
    }
}
