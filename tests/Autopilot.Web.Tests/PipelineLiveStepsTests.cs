using System.Text.Json;
using Autopilot.Core.Facts;
using Autopilot.Core;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;

namespace Autopilot.Web.Tests;

/// <summary>Live sub-steps of the Pipeline stepper from the stored steps and the pool slot (task 452).</summary>
public sealed class PipelineLiveStepsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);

    private static AgentRunRecord Run(long id, string role, int minute, int? round = null, int? attempt = 1, bool? ok = true, int length = 2) =>
        new(id, "7", "pool-1", role, round, attempt, T0.AddMinutes(minute), ok is null ? null : T0.AddMinutes(minute + length), ok,
            TokenUsage.Zero, 0m, null, null);

    private static PoolSlot Slot(string stage, int minute) => new("7", "running", "slot 1", T0, stage, 1, T0.AddMinutes(minute));

    private static Dictionary<string, PipelineStage> ByStep(IReadOnlyList<PipelineStage> stages) => stages.ToDictionary(s => s.Step);

    private static string[] Chips(PipelineStage s) => s.SubSteps.Select(x => $"{x.Name}:{x.State}").ToArray();

    private static PipelineStage GateStage(string? outcome, string? details, bool ok, string? error = null)
    {
        var gate = new AgentRunRecord(2, "7", "pool-1", AgentRunRoles.Approve, null, 1, T0.AddMinutes(5), T0.AddMinutes(9), ok, TokenUsage.Zero, 0m, null, error, outcome, details);
        return ByStep(PipelineRunView.StagesOf([Run(1, AgentRunRoles.Builder, 0, 1), gate], null))["Gate"];
    }

    [Theory]
    [InlineData("fixed-after-review", "fixed after review, 1 round", "the reviewer asked for changes; 1 fix round fixed them")]
    [InlineData("fixed-after-tests", "fixed after tests, 1 round", "the build or the tests failed on a clean checkout; 1 fix round fixed them")]
    public void A_gate_fixed_in_a_round_is_a_done_chip_with_a_note_and_does_not_fail_Approve(string outcome, string note, string hint)
    {
        var stage = GateStage(outcome, "1 round", ok: true);
        // A gate that passed shows as its checks; the note sits on the first one.
        var gate = stage.SubSteps.Single(c => c.Name == "Builds");
        Assert.All(stage.SubSteps.Where(c => c.Name is "Tests pass" or "Scope" or "Evidence"), c => Assert.Equal("done", c.State));
        Assert.Equal("done", gate.State);
        Assert.Equal(note, gate.Note);
        Assert.Equal(hint, gate.Hint);
        Assert.NotEqual("problem", stage.State);
    }

    [Fact]
    public void A_gate_rejected_after_a_fix_round_is_a_problem_chip_with_the_first_finding_and_fails_Approve()
    {
        var stage = GateStage("rejected-after-fix", "1 round", ok: false, error: "tests.pass: 2 failed\nsecond line");
        var gate = stage.SubSteps.Single(c => c.Name == "Gate");
        Assert.Equal("problem", gate.State);
        Assert.Equal("rejected after 1 fix round", gate.Note);
        Assert.Equal("rejected after 1 fix round. tests.pass: 2 failed", gate.Hint);
        Assert.Equal("problem", stage.State);
        Assert.Equal("rejected after 2 fix rounds", GateStage("rejected-after-fix", "2 rounds", ok: false).SubSteps.Single(c => c.Name == "Gate").Note);
        Assert.Equal("rejected after a fix round", GateStage("rejected-after-fix", null, ok: false).SubSteps.Single(c => c.Name == "Gate").Note);
    }

    [Fact]
    public void A_gate_without_an_outcome_has_no_note()
    {
        var gate = GateStage(null, null, ok: true).SubSteps.Single(c => c.Name == "Builds");
        Assert.Null(gate.Note);
        Assert.Null(gate.Hint);
        Assert.Equal("done", gate.State);
    }

    [Fact]
    public void Stored_steps_become_chips_with_their_state_and_time_and_the_running_one_is_current()
    {
        var stages = ByStep(PipelineRunView.StagesOf([
            Run(1, AgentRunRoles.Triage, 0),
            Run(2, AgentRunRoles.Builder, 2, 1, length: 5),
            Run(3, AgentRunRoles.Reviewer, 8, 1),
            Run(4, AgentRunRoles.Builder, 10, 2, ok: false),
            Run(5, AgentRunRoles.Reviewer, 13, 2, ok: null),
        ], null));

        Assert.Equal(["Triage", "Spec", "Build", "Gate", "Merge"], PipelineRunView.StagesOf([], null).Select(s => s.Step));
        Assert.Empty(stages["Triage"].SubSteps);
        Assert.Equal(["Code:done", "Review:done", "Code:problem", "Review:current"], Chips(stages["Build"]));
        Assert.Equal(["Builds:pending", "Tests pass:pending", "Scope:pending", "Evidence:pending"], Chips(stages["Gate"]));
        Assert.Equal("5 min", stages["Build"].SubSteps[0].Time);
        Assert.Equal(T0.AddMinutes(13), stages["Build"].SubSteps[3].Since);
        Assert.Equal("current", stages["Build"].State);
        Assert.Equal("done", stages["Triage"].State);
        Assert.Equal(["Draft PR:pending", "PR review:pending", "Merged:pending"], Chips(stages["Merge"]));
    }

    [Theory]
    [InlineData(false, false, false, "dev:pending", "prod:pending")]
    [InlineData(false, false, true, "dev:current", "prod:pending")]
    [InlineData(true, false, true, "dev:done", "prod:current")]
    [InlineData(false, true, false, "dev:done", "prod:done")]
    public void Verify_has_the_sub_steps_dev_and_prod_from_the_verified_labels(bool dev, bool prod, bool due, string first, string second)
    {
        string[] labels = [.. dev ? new[] { PipelineSteps.VerifiedDev } : [], .. prod ? new[] { PipelineSteps.VerifiedProd } : []];
        var verify = PipelineLiveSteps.StagesOf([], null, labels, due).Single(s => s.Id == "verify");
        Assert.Equal("Verify", verify.Step);
        Assert.Equal([first, second], Chips(verify));
    }

    [Fact]
    public void The_red_test_step_is_the_Red_Test_chip_of_Build_before_the_implementer_and_a_skipped_one_shows_as_off()
    {
        var done = ByStep(PipelineRunView.StagesOf([
            Run(1, AgentRunRoles.Triage, 0),
            Run(2, AgentRunRoles.RedTest, 2),
            Run(3, AgentRunRoles.Builder, 5, 1),
        ], null));
        Assert.Equal(["Red test:done", "Fix:done", "Green test:pending", "Review:pending"], Chips(done["Build"]));

        // A skipped step ended with no result; its reason is in the error column and it is not a problem.
        var skipped = new AgentRunRecord(2, "7", "pool-1", AgentRunRoles.RedTest, null, 1, T0.AddMinutes(2), T0.AddMinutes(2), null, TokenUsage.Zero, null, null, "nothing testable");
        var stages = ByStep(PipelineRunView.StagesOf([Run(1, AgentRunRoles.Triage, 0), skipped, Run(3, AgentRunRoles.Builder, 5, 1)], null));
        Assert.Equal("Red test:off", Chips(stages["Build"])[0]);
    }
    [Fact]
    public void A_second_attempt_numbers_its_chips_and_conflicts_publish_and_merge_are_shown()
    {
        var stages = ByStep(PipelineRunView.StagesOf([
            Run(1, AgentRunRoles.Builder, 0, 1),
            Run(2, AgentRunRoles.Approve, 3, ok: false),
            Run(3, AgentRunRoles.Builder, 5, 1, attempt: 2),
            Run(4, AgentRunRoles.Conflicts, 7, attempt: 2),
            Run(5, AgentRunRoles.Approve, 8, attempt: 2),
            Run(6, AgentRunRoles.DraftPr, 9, attempt: 2),
            Run(7, AgentRunRoles.Merge, 10, attempt: 2),
        ], null));

        Assert.Equal(["Code:done", "Code (attempt 2):done", "Conflicts (attempt 2):done", "Review:pending"], Chips(stages["Build"]));
        Assert.Equal(["Gate:problem", "Builds:done", "Tests pass:done", "Scope:done", "Evidence:done"], Chips(stages["Gate"]).Where(c => !c.EndsWith(":pending", StringComparison.Ordinal)));
        Assert.Equal(["Draft PR (attempt 2):done", "Pool branch:done", "Merged:pending"], Chips(stages["Merge"]));
    }

    [Fact]
    public void In_the_full_pipeline_a_kept_merge_is_pool_branch_and_recheck_done_and_a_merge_the_check_undid_fails_recheck()
    {
        var full = new PipelineShape(true, false, false, false, false, false);
        AgentRunRecord Merge(bool ok, string? error) =>
            new(7, "7", "pool-1", AgentRunRoles.Merge, null, 1, T0.AddMinutes(10), T0.AddMinutes(12), ok, TokenUsage.Zero, 0m, null, error);
        IReadOnlyList<AgentRunRecord> Runs(AgentRunRecord merge) => [Run(1, AgentRunRoles.Builder, 0, 1), Run(2, AgentRunRoles.Approve, 3), Run(3, AgentRunRoles.DraftPr, 8), merge];

        var kept = ByStep(PipelineLiveSteps.StagesOf(Runs(Merge(true, null)), null, shape: full));
        Assert.Equal(["Draft PR:done", "Pool branch:done", "Recheck:done", "Merged:pending"], Chips(kept["Merge"]));

        var undone = ByStep(PipelineLiveSteps.StagesOf(Runs(Merge(false, $"{IntegrationService.VerifyFailedPrefix} 7 into integration/x; the merge was undone. error CS1002")), null, shape: full));
        Assert.Equal(["Draft PR:done", "Pool branch:done", "Recheck:problem", "Merged:pending"], Chips(undone["Merge"]));
        Assert.Contains("the merge was undone", undone["Merge"].SubSteps[2].Hint, StringComparison.Ordinal);

        var conflict = ByStep(PipelineLiveSteps.StagesOf(Runs(Merge(false, "Task 7 conflicts with what is already in integration/x.")), null, shape: full));
        Assert.Equal(["Draft PR:done", "Pool branch:problem", "Recheck:pending", "Merged:pending"], Chips(conflict["Merge"]));

        // The simple pipeline has no Recheck chip.
        Assert.Equal(["Draft PR:done", "Pool branch:done", "Merged:pending"], Chips(ByStep(PipelineLiveSteps.StagesOf(Runs(Merge(true, null)), null))["Merge"]));
    }

    [Fact]
    public void Without_stored_steps_the_pool_slot_lights_its_stage_and_the_steps_before_it_are_done()
    {
        var gate = ByStep(PipelineRunView.StagesOf([], Slot(PoolStages.Approve, 9)));
        Assert.Empty(gate["Triage"].SubSteps);
        Assert.Equal("done", gate["Triage"].State);
        Assert.Equal(["Code:done", "Review:done"], Chips(gate["Build"]));
        Assert.Equal(["Builds:current", "Tests pass:pending", "Scope:pending", "Evidence:pending"], Chips(gate["Gate"]));
        Assert.Equal(T0.AddMinutes(9), gate["Gate"].SubSteps[0].Since);

        var review = ByStep(PipelineRunView.StagesOf([], Slot(PoolStages.Review(2), 9)));
        Assert.Equal(["Code:done", "Review:current"], Chips(review["Build"]));
        Assert.Equal(["Builds:pending", "Tests pass:pending", "Scope:pending", "Evidence:pending"], Chips(review["Gate"]));

        var waiting = ByStep(PipelineRunView.StagesOf([], Slot(PoolStages.MergeWait, 20)));
        Assert.Equal(["Pool branch:current", "Merged:pending"], Chips(waiting["Merge"]));
        Assert.All(new[] { "Build", "Gate" }.SelectMany(s => waiting[s].SubSteps), x => Assert.Equal("done", x.State));
        Assert.Equal("current", waiting["Merge"].State);

        var merging = ByStep(PipelineRunView.StagesOf([], Slot(PoolStages.Merging, 21)));
        Assert.Equal(["Pool branch:current", "Merged:pending"], Chips(merging["Merge"]));
    }

    [Fact]
    public void A_waiting_to_merge_slot_is_added_after_the_stored_steps_and_a_running_record_is_not_doubled()
    {
        var waiting = ByStep(PipelineRunView.StagesOf([Run(1, AgentRunRoles.Builder, 0, 1), Run(2, AgentRunRoles.DraftPr, 4)], Slot(PoolStages.MergeWait, 6)));
        Assert.Equal(["Draft PR:done", "Pool branch:current", "Merged:pending"], Chips(waiting["Merge"]));

        var running = ByStep(PipelineRunView.StagesOf([Run(1, AgentRunRoles.Builder, 0, 1, ok: null)], Slot(PoolStages.Build, 0)));
        Assert.Equal(["Code:current", "Review:pending"], Chips(running["Build"]));
    }

    [Fact]
    // Task 565: the Pool page chip shows the slice the implementer works on.
    public void A_slice_stage_shows_slice_k_of_n_and_its_title_on_the_implementer_chip()
    {
        var stage = PoolStages.Slice(Autopilot.Core.Prompts.PromptLibrary.SliceLabel(2, 4, "Filter the list by state"));
        Assert.Equal("build, slice 2 of 4: Filter the list by state", stage);

        // An older pool stores no step: the slot's stage alone makes the chip.
        var slotOnly = ByStep(PipelineRunView.StagesOf([], Slot(stage, 9)));
        Assert.Equal(["Code (slice 2 of 4: Filter the list by state):current", "Review:pending"], Chips(slotOnly["Build"]));
        Assert.Equal(T0.AddMinutes(9), slotOnly["Build"].SubSteps[0].Since);
        Assert.Empty(slotOnly["Triage"].SubSteps);
        Assert.Equal("done", slotOnly["Triage"].State);

        // The pool stores a running implementer round per slice: that chip names the slice too.
        var stored = ByStep(PipelineRunView.StagesOf([
            Run(1, AgentRunRoles.Triage, 0),
            Run(2, AgentRunRoles.Builder, 2, 1),
            Run(3, AgentRunRoles.Builder, 5, 2, ok: null),
        ], Slot(stage, 5)));
        Assert.Equal(["Code:done", "Code (slice 2 of 4: Filter the list by state):current", "Review:pending"], Chips(stored["Build"]));
    }

    [Theory]
    [InlineData(1, 1, "Only slice")]
    [InlineData(6, 6, "Show the current slice of a long slice plan on the Pool page and in the run log, with its title kept whole: (with a colon) and brackets [x] even when it is far longer than the chip")]
    public void A_slice_stage_keeps_the_whole_title_for_one_slice_and_a_long_title(int number, int count, string title)
    {
        var stage = PoolStages.Slice(Autopilot.Core.Prompts.PromptLibrary.SliceLabel(number, count, title));

        var slotOnly = ByStep(PipelineRunView.StagesOf([], Slot(stage, 3)));
        Assert.Equal($"Code (slice {number} of {count}: {title}):current", Chips(slotOnly["Build"])[0]);

        var stored = ByStep(PipelineRunView.StagesOf([Run(1, AgentRunRoles.Builder, 0, number, ok: null)], Slot(stage, 0)));
        Assert.Equal($"Code (slice {number} of {count}: {title}):current", Chips(stored["Build"])[0]);
        Assert.Equal("current", stored["Build"].State);
    }

    [Fact]
    public void A_task_that_never_ran_shows_pending_chips_and_no_verify_note()
    {
        var stages = ByStep(PipelineRunView.StagesOf([], null));
        Assert.Empty(stages["Triage"].SubSteps);
        Assert.Equal(["Spec:pending"], Chips(stages["Spec"]));
        Assert.All(stages["Build"].SubSteps, x => Assert.Equal("pending", x.State));
        Assert.False(stages.ContainsKey("Verify")); // without labels the card's own chips stay
        Assert.All(stages.Values, s => Assert.Null(s.State));
    }

    [Fact]
    public async Task The_steps_endpoint_returns_live_stages_from_the_running_slot()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var state = new PoolStateStore(ui.Workspace, "demo");
        state.SetSlot("7", "running", "slot 1", T0);
        state.SetStage("7", PoolStages.MergeWait, 1, T0.AddMinutes(3));
        state.Beat(4242, DateTimeOffset.UtcNow); // a live pool owns the slot (#575, ADR 0202)
        ui.AliveProcesses.Add(4242);

        var (_, body) = await ui.GetAsync("/api/projects/demo/tasks/7/steps");

        Assert.True(body.GetProperty("live").GetBoolean());
        var merge = body.GetProperty("stages").EnumerateArray().Single(s => s.GetProperty("step").GetString() == "Merge");
        Assert.Equal("current", merge.GetProperty("state").GetString());
        Assert.Equal("Pool branch", merge.GetProperty("subSteps")[0].GetProperty("name").GetString());

        var (_, idle) = await ui.GetAsync("/api/projects/demo/tasks/8/steps");
        Assert.False(idle.GetProperty("live").GetBoolean());
    }

    [Fact]
    public void The_stepper_takes_the_live_stages_pulses_the_current_chip_and_shows_times()
    {
        var r = RunNode("""
            const { detailPanel } = await import('./pipeline.js');
            const card = { detail: { meta: [], result: '-', note: '-' }, dots: [],
              stages: [{ step: 'Triage', id: 'triage', state: 'done', subSteps: [] }, { step: 'Build', id: 'build', state: 'pending', subSteps: [{ name: 'Implementer 1', state: 'pending' }] }, { step: 'Spec', id: 'spec', state: 'pending', subSteps: [] }] };
            const steps = { live: true, log: [], cost: { total: 'n/a', rows: [] }, stages: [
              { step: 'Build', id: 'build', state: 'current', subSteps: [{ name: 'Implementer 1', state: 'done', time: '5 min' }, { name: 'Review 1', state: 'current', since: new Date(Date.now() - 120000).toISOString() }] },
              { step: 'Spec', id: 'spec', state: null, subSteps: [{ name: 'Spec', state: 'off' }] }] };
            const panel = detailPanel('k', { id: 7, title: 't' }, card, { tab: 'progress' }, () => {}, [], async () => {}, steps);
            const stageEls = find(panel, e => e.tag === 'li' && e.attrs['data-stage'] !== undefined);
            const chips = find(panel, e => e.tag === 'li' && has(e, 'sub'));
            console.log(JSON.stringify({
              stages: stageEls.map(e => `${e.attrs['data-stage']}:${[...e.set].join(' ')}`),
              chips: chips.map(e => `${text(e)}|${e.attrs.title}|${[...e.set].join(' ')}`), // task 646: the time is only in the tooltip
            }));
            """);
        if (r is not { } v) return;
        var stages = v.GetProperty("stages").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Contains("Build:stage current", stages);
        Assert.Contains("Triage:stage done", stages);
        var chips = v.GetProperty("chips").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Contains(chips, c => c.StartsWith("Implementer 1", StringComparison.Ordinal) && c.Contains("5 min", StringComparison.Ordinal) && c.EndsWith("sub done", StringComparison.Ordinal));
        Assert.Contains(chips, c => c.StartsWith("Review 1", StringComparison.Ordinal) && c.Contains("2 min", StringComparison.Ordinal) && c.Contains("current", StringComparison.Ordinal) && c.Contains("pulse", StringComparison.Ordinal));
        Assert.Contains(chips, c => c.StartsWith("Spec", StringComparison.Ordinal) && c.EndsWith("sub off", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("claude-opus-5-5", "opus")]
    [InlineData("claude-sonnet-5-5", "sonnet")]
    [InlineData(null, null)]
    public void The_first_step_is_Triage_with_no_sub_step_and_carries_the_badge_of_the_triage_run(string? model, string? by)
    {
        var triage = Run(1, AgentRunRoles.Triage, 0) with { Model = model };

        var stage = Assert.Single(PipelineRunView.StagesOf([triage], null), s => s.Id == "intake");

        Assert.Equal("Triage", stage.Step);
        Assert.Empty(stage.SubSteps);
        Assert.Equal((by, model), (stage.By, stage.Model));
    }

    [Fact]
    public void A_triage_that_runs_makes_the_step_current_and_the_panel_live()
    {
        var stages = PipelineRunView.StagesOf([Run(1, AgentRunRoles.Triage, 0, ok: null)], null);

        Assert.Empty(stages[0].SubSteps);
        Assert.Equal("current", stages[0].State);
        Assert.True(PipelineLiveSteps.IsLive(stages));
    }

    [Fact]
    public void A_task_triaged_again_shows_the_badge_of_the_latest_triage()
    {
        var stage = PipelineRunView.StagesOf([Run(1, AgentRunRoles.Triage, 0) with { Model = "claude-sonnet-5-5" }, Run(2, AgentRunRoles.Triage, 5) with { Model = "claude-opus-5-5" }], null)[0];

        Assert.Equal("opus", stage.By);
    }

    [Fact]
    public void The_stepper_draws_the_triage_badge_on_the_step_and_no_sub_step()
    {
        var r = RunNode("""
            const { detailPanel } = await import('./pipeline.js');
            const card = { detail: { meta: [], result: '-', note: '-' }, dots: [], stages: [{ step: 'Triage', id: 'intake', state: 'done', subSteps: [] }, { step: 'Build', id: 'build', state: 'pending', subSteps: [] }] };
            const steps = { live: true, log: [], cost: { total: 'n/a', rows: [] }, models: [],
              stages: [{ step: 'Triage', id: 'intake', state: 'done', by: 'opus', model: 'claude-opus-5-5', subSteps: [] }, { step: 'Build', id: 'build', state: 'pending', subSteps: [] }] };
            const panel = detailPanel('k', { id: 7, title: 't' }, card, { tab: 'progress' }, () => {}, [], async () => {}, steps);
            const stages = find(panel, e => e.tag === 'li' && e.attrs['data-stage'] !== undefined);
            console.log(JSON.stringify({ chips: find(panel, e => e.tag === 'li' && has(e, 'sub')).length,
              names: stages.map(s => text(find(s, x => has(x, 'stage-name'))[0])) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("chips").GetInt32());
        Assert.Equal(["TriageOPUS", "Build"], v.GetProperty("names").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void No_stage_has_a_model_line_and_no_chip_says_a_raw_model_id()
    {
        var r = RunNode("""
            const { detailPanel } = await import('./pipeline.js');
            const card = { detail: { meta: [], result: '-', note: '-' }, dots: [], stages: [['Build', 'build'], ['Gate', 'approve'], ['Merge', 'merge']].map(([s, id]) => ({ step: s, id, state: 'pending', subSteps: [] })) };
            const steps = { live: true, log: [], cost: { total: 'n/a', rows: [] },
              models: [{ stage: 'Build', role: 'implementer', model: 'claude-opus-5-5' }],
              stages: [
                { step: 'Build', id: 'build', state: 'done', subSteps: [{ name: 'Code', state: 'done', model: 'claude-opus-5-5', by: 'opus' }] },
                { step: 'Gate', id: 'approve', state: 'current', subSteps: [{ name: 'Builds', state: 'current', by: 'code', rules: 'tests.build' }] },
                { step: 'Merge', id: 'merge', state: 'pending', subSteps: [{ name: 'Pool branch', state: 'pending' }] }] };
            const panel = detailPanel('k', { id: 7, title: 't' }, card, { tab: 'progress' }, () => {}, [], async () => {}, steps);
            const chips = find(panel, e => e.tag === 'li' && has(e, 'sub'));
            console.log(JSON.stringify({ rows: find(panel, e => e.attrs && e.attrs['data-part'] === 'stage-model').length,
              names: chips.map(c => text(find(c, x => has(x, 'sname'))[0])), who: chips.map(c => find(c, x => x.attrs && x.attrs['data-part'] === 'who').map(text).join('')),
              titles: chips.map(c => c.attrs.title) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("rows").GetInt32());
        Assert.Equal(["Code", "Builds", "Pool branch"], v.GetProperty("names").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["OPUS", "CODE", ""], v.GetProperty("who").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("claude-opus-5-5", v.GetProperty("titles")[0].GetString(), StringComparison.Ordinal);
        Assert.Contains("Rules: tests.build", v.GetProperty("titles")[1].GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(".stepper .stage-model", WwwrootFiles.Read("app.css"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_gate_wait_is_labelled_Waiting_not_by_its_raw_id()
    {
        var wait = new AgentRunRecord(2, "7", "pool-1", AgentRunRoles.ApproveWait, null, 1, T0.AddMinutes(5), T0.AddMinutes(9), true, TokenUsage.Zero, 0m, null, null);
        var approve = ByStep(PipelineRunView.StagesOf([Run(1, AgentRunRoles.Builder, 0, 1), wait], null))["Gate"];
        Assert.Contains(approve.SubSteps, c => c.Name == "Waiting");
        Assert.DoesNotContain(approve.SubSteps, c => c.Name.Contains("approve-wait", StringComparison.Ordinal));
    }

    [Fact]
    public void A_badge_names_the_model_family_code_or_a_person_and_its_tooltip_the_short_model_name()
    {
        var r = RunNode("""
            const { whoBadge, shortModel } = await import('./pipeline.js');
            const badge = (by, model) => { const b = whoBadge(by, model); return b ? `${b.attrs.class}|${text(b)}|${b.attrs.title}` : null; };
            console.log(JSON.stringify({ short: [shortModel('claude-opus-5-5'), shortModel('gpt-x'), shortModel(null)],
              badges: [badge('opus', 'claude-opus-5-5'), badge('sonnet', 'claude-sonnet-5-5'), badge('code'), badge('human'), badge('gpt-x', 'gpt-x'), badge(null, 'claude-opus-5-5')] }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["Opus 5.5", "gpt-x", "default model"], v.GetProperty("short").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["who opus|OPUS|Model Opus 5.5", "who sonnet|SONNET|Model Sonnet 5.5", "who code|CODE|Done by code", "who human|HUMAN|Done by a person", "who other|GPT-X|Model gpt-x", null],
            v.GetProperty("badges").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    // Owner, 30 Nov: a sub-step is shown once within an attempt; a retry that passed turns the red chip green.
    // Owner, 6 Dec: several attempts are grouped under a header each, only the last one open, with no "×N".
    public void Several_attempts_are_grouped_under_a_header_each_and_only_the_last_is_open()
    {
        var r = RunNode("""
            const { detailPanel } = await import('./pipeline.js');
            const card = { detail: { meta: [], result: '-', note: '-' }, dots: [], stages: [{ step: 'Build', id: 'build', state: 'pending', subSteps: [] }] };
            const steps = { live: true, log: [], cost: { total: 'n/a', rows: [] }, stages: [{ step: 'Build', id: 'build', state: 'current', subSteps: [
              { name: 'Implementer 1', state: 'done', time: '5 min' }, { name: 'Gate', state: 'paused', time: '60 min', note: 'gate timed out, not judged' },
              { name: 'Implementer 1 (attempt 2)', state: 'done', time: '14 min' }, { name: 'Review 1 (attempt 2)', state: 'problem', time: '26 s' },
              { name: 'Review 1 (attempt 2)', state: 'done', time: '43 s' }, { name: 'Gate', state: 'current', since: new Date().toISOString() }, { name: 'Publish', state: 'pending' }] }] };
            const panel = detailPanel('k', { id: 7, title: 't' }, card, { tab: 'progress' }, () => {}, [], async () => {}, steps);
            const heads = find(panel, e => has(e, 'attempt-head'));
            const chips = () => find(panel, e => has(e, 'substeps-group')).flatMap(g => find(g, e => e.tag === 'li' && has(e, 'sub'))
              .map(c => ({ text: text(c), cls: [...c.set].join(' '), attempt: c.attrs['data-attempt'], hidden: g.attrs.hidden !== undefined && g.attrs.hidden !== false })));
            const before = chips();
            const headsBefore = heads.map(e => ({ text: text(find(e, x => has(x, 'attempt-text'))[0]), all: text(e), cls: [...e.set].join(' '), open: e.attrs['aria-expanded'], title: e.attrs.title ?? null }));
            heads[0].listeners.click();
            const opened = chips().filter(c => !c.hidden).length;
            console.log(JSON.stringify({ heads: headsBefore, before, opened, firstOpen: heads[0].attrs['aria-expanded'] }));
            """);
        if (r is not { } v) return;
        var heads = v.GetProperty("heads").EnumerateArray().ToArray();
        Assert.Equal(2, heads.Length);
        // Owner, 6 Dec: the header names no reason, only its colour says how the attempt ended; the reason is the tooltip.
        Assert.Equal("Attempt 1", heads[0].GetProperty("text").GetString());
        Assert.DoesNotContain("timed out", heads[0].GetProperty("all").GetString(), StringComparison.Ordinal);
        Assert.Equal("attempt-head paused", heads[0].GetProperty("cls").GetString());
        Assert.Equal("gate timed out, not judged", heads[0].GetProperty("title").GetString());
        Assert.Equal("false", heads[0].GetProperty("open").GetString());
        Assert.Equal("Attempt 2", heads[1].GetProperty("text").GetString());
        Assert.Equal("attempt-head current", heads[1].GetProperty("cls").GetString());
        Assert.Equal("true", heads[1].GetProperty("open").GetString());

        var chips = v.GetProperty("before").EnumerateArray().Select(c => (Text: c.GetProperty("text").GetString()!, Cls: c.GetProperty("cls").GetString()!,
            Attempt: c.GetProperty("attempt").GetString(), Hidden: c.GetProperty("hidden").GetBoolean())).ToArray();
        Assert.Equal(6, chips.Length);
        Assert.All(chips, c => Assert.DoesNotContain("×", c.Text, StringComparison.Ordinal));
        Assert.Equal(["1", "1", "2", "2", "2", "2"], chips.Select(c => c.Attempt));
        Assert.Equal([true, true, false, false, false, false], chips.Select(c => c.Hidden));
        Assert.Contains("paused", chips[1].Cls, StringComparison.Ordinal); // the timed-out gate is amber, not red
        Assert.StartsWith("Review 1", chips[3].Text, StringComparison.Ordinal);
        Assert.Contains("done", chips[3].Cls, StringComparison.Ordinal); // the retry within attempt 2 passed
        Assert.StartsWith("Gate", chips[4].Text, StringComparison.Ordinal);
        Assert.StartsWith("Publish", chips[5].Text, StringComparison.Ordinal);
        Assert.Equal(6, v.GetProperty("opened").GetInt32()); // a click on a folded header opens it
        Assert.Equal("true", v.GetProperty("firstOpen").GetString());
    }

    [Fact]
    public void One_attempt_has_no_header_and_an_earlier_attempts_failure_is_not_the_last_failure()
    {
        var r = RunNode("""
            const { detailPanel, implementFailure } = await import('./pipeline.js');
            const card = { detail: { meta: [], result: '-', note: '-' }, dots: [], stages: [{ step: 'Build', id: 'build', state: 'pending', subSteps: [] }] };
            const one = { live: true, log: [], cost: { total: 'n/a', rows: [] }, stages: [{ step: 'Build', id: 'build', state: null, subSteps: [
              { name: 'Implementer 1', state: 'done' }, { name: 'Review 1', state: 'done' }, { name: 'Gate', state: 'problem' }, { name: 'Publish', state: 'pending' }] }] };
            const panel = detailPanel('k', { id: 7, title: 't' }, card, { tab: 'progress' }, () => {}, [], async () => {}, one);
            const stage = subSteps => ({ stages: [{ step: 'Build', id: 'build', subSteps }] });
            console.log(JSON.stringify({
              heads: find(panel, e => has(e, 'attempt-head')).length,
              chips: find(panel, e => e.tag === 'li' && has(e, 'sub')).map(c => ({ text: text(c), hidden: 'hidden' in c.attrs, attempt: c.attrs['data-attempt'] ?? null })),
              one: implementFailure(one),
              timedOut: implementFailure(stage([{ name: 'Implementer 1', state: 'done' }, { name: 'Gate', state: 'paused', note: 'gate timed out, not judged' }])),
              later: implementFailure(stage([{ name: 'Review 1', state: 'problem' }, { name: 'Implementer 1 (attempt 2)', state: 'done' }, { name: 'Gate (attempt 2)', state: 'done' }])),
              second: implementFailure(stage([{ name: 'Gate', state: 'paused' }, { name: 'Implementer 1 (attempt 2)', state: 'done' }, { name: 'Gate (attempt 2)', state: 'problem' }])),
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("heads").GetInt32());
        var chips = v.GetProperty("chips").EnumerateArray().ToArray();
        Assert.Equal(4, chips.Length);
        Assert.All(chips, c => Assert.False(c.GetProperty("hidden").GetBoolean()));
        Assert.All(chips, c => Assert.Equal(JsonValueKind.Null, c.GetProperty("attempt").ValueKind));
        Assert.Equal("Gate", v.GetProperty("one").GetProperty("at").GetString());
        Assert.Equal(1, v.GetProperty("one").GetProperty("attempts").GetInt32());
        Assert.Equal(JsonValueKind.Null, v.GetProperty("timedOut").ValueKind);
        Assert.Equal(JsonValueKind.Null, v.GetProperty("later").ValueKind);
        Assert.Equal("Gate", v.GetProperty("second").GetProperty("at").GetString());
        Assert.Equal(2, v.GetProperty("second").GetProperty("attempts").GetInt32());
    }

    [Fact]
    // Task 762: a gate that ran out of gate.commandTimeoutMinutes judged nothing: it is paused like a usage limit, not a problem.
    public void A_timed_out_gate_is_paused_with_a_note_not_a_problem_and_the_next_attempt_gets_its_pending_chips()
    {
        var timeout = Autopilot.Core.Facts.GateTimeout.Message(TimeSpan.FromMinutes(60), "the task branch");
        var timedOutGate = new AgentRunRecord(3, "7", "pool-1", AgentRunRoles.Approve, null, 1, T0.AddMinutes(4), T0.AddMinutes(64), false, TokenUsage.Zero, null, null, timeout);
        var failedGate = timedOutGate with { Error = "Tests failed: 3 of 120." };

        var stages = ByStep(PipelineRunView.StagesOf([
            Run(1, AgentRunRoles.Builder, 0, 1),
            Run(2, AgentRunRoles.Reviewer, 2, 1),
            timedOutGate,
        ], null));
        var gate = stages["Gate"].SubSteps.Single(c => c.Name == "Gate");
        Assert.Equal(DotState.Paused, gate.State);
        Assert.NotEqual(DotState.Problem, gate.State);
        Assert.Equal(PipelineLiveSteps.GateTimedOutNote, gate.Note);
        Assert.NotEqual(DotState.Problem, stages["Gate"].State);
        Assert.NotEqual(DotState.Pending, stages["Merge"].State);

        // A gate that judged the change and failed it stays a problem.
        var failed = ByStep(PipelineRunView.StagesOf([Run(1, AgentRunRoles.Builder, 0, 1), failedGate], null));
        Assert.Equal(DotState.Problem, failed["Gate"].SubSteps.Single(c => c.Name == "Gate").State);
        Assert.Null(failed["Gate"].SubSteps.Single(c => c.Name == "Gate").Note);
        Assert.Equal(DotState.Problem, failed["Gate"].State);
        Assert.Equal(DotState.Done, failed["Build"].State);
        Assert.Equal(DotState.Pending, failed["Merge"].State);

        // Attempt 2 restarts at Implementer 1: Review 1, Gate and Publish are pending for it, and attempt 1's failed review does not fail it.
        var second = ByStep(PipelineRunView.StagesOf([
            Run(1, AgentRunRoles.Builder, 0, 1),
            Run(2, AgentRunRoles.Reviewer, 2, 1, ok: false),
            timedOutGate,
            Run(4, AgentRunRoles.Builder, 70, 1, attempt: 2),
        ], null));
        Assert.Equal(["Code:done", "Review:problem", "Code (attempt 2):done", "Review:pending"], Chips(second["Build"]));
        Assert.Equal(["Gate:paused", "Builds:pending", "Tests pass:pending", "Scope:pending", "Evidence:pending"], Chips(second["Gate"]));
        Assert.Null(second["Build"].State);
    }

    [Fact]
    // Task 762: the pool resumed the task after a reboot in a new pool run that kept attempt 1. A new run id starts a new attempt.
    public void A_new_pool_run_starts_a_new_attempt_even_when_the_attempt_field_stays_1()
    {
        AgentRunRecord R(long id, string run, string role, int minute, int? round = null, int? attempt = 1, bool? ok = true, string? error = null) =>
            new(id, "7", run, role, round, attempt, T0.AddMinutes(minute), ok is null && error is null ? null : T0.AddMinutes(minute + 2), ok, TokenUsage.Zero, 0m, null, error);
        var timeout = Autopilot.Core.Facts.GateTimeout.Message(TimeSpan.FromMinutes(60), "the task branch");

        var stages = ByStep(PipelineRunView.StagesOf([
            R(1, "run-a", AgentRunRoles.Triage, 0, attempt: null),
            R(2, "run-b", AgentRunRoles.Builder, 10, 1),
            R(3, "run-b", AgentRunRoles.Reviewer, 20, 1),
            R(4, "run-b", AgentRunRoles.Builder, 22, 2),
            R(5, "run-b", AgentRunRoles.Reviewer, 30, 2),
            R(6, "run-b", AgentRunRoles.Conflicts, 32),
            R(7, "run-b", AgentRunRoles.Approve, 40, ok: false, error: timeout),
            R(8, "run-c", AgentRunRoles.Conflicts, 120),
            R(9, "run-c", AgentRunRoles.Builder, 150, 1, ok: null),
        ], null));

        Assert.Equal(["Code:done", "Review:done", "Code:done", "Review:done", "Conflicts:done", "Conflicts:done", "Code:current", "Review:pending"], Chips(stages["Build"]));
        Assert.Equal([1, 1, 1, 1, 1, 2, 2, 2], stages["Build"].SubSteps.Select(c => c.Attempt ?? 0));
        Assert.Equal(["Gate:paused", "Builds:pending", "Tests pass:pending", "Scope:pending", "Evidence:pending"], Chips(stages["Gate"]));
        Assert.Equal([1, 2, 2, 2, 2], stages["Gate"].SubSteps.Select(c => c.Attempt ?? 0));
        Assert.Empty(stages["Triage"].SubSteps);
        Assert.Equal("current", stages["Build"].State);

        // Several pool runs, each with attempts 1 and 2 (task 769): a group per (run, attempt) pair, in the order they ran.
        var many = ByStep(PipelineRunView.StagesOf([
            R(1, "run-a", AgentRunRoles.Builder, 0, 1),
            R(2, "run-a", AgentRunRoles.Builder, 5, 2, ok: false),
            R(3, "run-b", AgentRunRoles.Builder, 10, 1),
            R(4, "run-b", AgentRunRoles.DraftPr, 15, ok: false, error: "not published"),
            R(5, "run-b", AgentRunRoles.Builder, 20, 1, attempt: 2),
            R(6, "run-b", AgentRunRoles.DraftPr, 25, attempt: 2, ok: false, error: "not published"),
            R(7, "run-c", AgentRunRoles.Builder, 30, 1),
            R(8, "run-c", AgentRunRoles.Approve, 35, ok: null),
        ], null));
        Assert.Equal([1, 1, 2, 3, 4, 4], many["Build"].SubSteps.Select(c => c.Attempt ?? 0));
        Assert.Equal([4, 4, 4, 4], many["Gate"].SubSteps.Select(c => c.Attempt ?? 0));
        Assert.Equal(["Builds:current", "Tests pass:pending", "Scope:pending", "Evidence:pending"], Chips(many["Gate"]));
    }

    [Fact]
    // Owner, 6 Dec, on the live page: groups only in Build, the order the chips ran in with pending last, a header that
    // wraps instead of overflowing, and a chevron that points down when open and right when folded.
    public void Only_Build_is_grouped_chips_keep_their_order_and_the_chevron_turns()
    {
        var r = RunNode("""
            const { detailPanel } = await import('./pipeline.js');
            const card = { detail: { meta: [], result: '-', note: '-' }, dots: [], stages: [{ step: 'Triage', id: 'triage', state: 'done', subSteps: [] }, { step: 'Build', id: 'build', state: 'pending', subSteps: [] }] };
            const steps = { live: true, log: [], cost: { total: 'n/a', rows: [] }, stages: [
              { step: 'Triage', id: 'triage', state: null, subSteps: [{ name: 'Triage', state: 'done' }, { name: 'spec (attempt 2)', state: 'off' }, { name: 'Triage', state: 'done' }] },
              { step: 'Build', id: 'build', state: 'current', subSteps: [
                { name: 'Implementer 1', state: 'done', attempt: 1 }, { name: 'Publish', state: 'problem', attempt: 1 },
                { name: 'Implementer 1', state: 'done', attempt: 2 }, { name: 'Review 1', state: 'done', attempt: 2 }, { name: 'Implementer 2', state: 'done', attempt: 2 },
                { name: 'Gate', state: 'current', attempt: 2 }, { name: 'Publish', state: 'pending', attempt: 2 }] }] };
            const panel = detailPanel('k', { id: 7, title: 't' }, card, { tab: 'progress' }, () => {}, [], async () => {}, steps);
            const stage = n => find(panel, e => e.tag === 'li' && e.attrs['data-stage'] === n)[0];
            const heads = find(panel, e => has(e, 'attempt-head'));
            const chev = () => heads.map(e => text(find(e, x => has(x, 'attempt-chevron'))[0]));
            const before = chev();
            heads[0].listeners.click();
            const after = chev();
            console.log(JSON.stringify({
              triageHeads: find(stage('Triage'), e => has(e, 'attempt-head')).length,
              triageChips: find(stage('Triage'), e => has(e, 'sub')).map(e => text(find(e, x => has(x, 'sname'))[0])),
              heads: heads.map(e => text(find(e, x => has(x, 'attempt-text'))[0])),
              headCls: heads.map(e => [...e.set].join(' ')),
              second: find(stage('Build'),e => has(e, 'sub') && e.attrs['data-attempt'] === '2').map(e => text(find(e, x => has(x, 'sname'))[0])),
              before, after,
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("triageHeads").GetInt32());
        Assert.Equal(["Triage", "spec", "Triage"], v.GetProperty("triageChips").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["Attempt 1", "Attempt 2"], v.GetProperty("heads").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["attempt-head problem", "attempt-head current"], v.GetProperty("headCls").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["Implementer 1", "Review 1", "Implementer 2", "Gate", "Publish"], v.GetProperty("second").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["▸", "▾"], v.GetProperty("before").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["▾", "▾"], v.GetProperty("after").EnumerateArray().Select(x => x.GetString()));

        // Owner, 9 Dec: the header stays on one line and is cut with an ellipsis on its text.
        var css = File.ReadAllText(WwwrootFiles.FullPath("app.css"));
        var rule = css[css.IndexOf(".substeps .attempt-head {", StringComparison.Ordinal)..];
        rule = rule[..rule.IndexOf('}', StringComparison.Ordinal)];
        Assert.Contains("white-space: nowrap", rule, StringComparison.Ordinal);
        Assert.Contains("display: block", rule, StringComparison.Ordinal); // a pill like a sub-step, starting on the left (not a centred flex button)
        Assert.Contains("text-align: left", rule, StringComparison.Ordinal);
        Assert.Contains(".substeps .attempt-head.problem {", css, StringComparison.Ordinal);
        Assert.Contains(".substeps .attempt-head.paused {", css, StringComparison.Ordinal);
        var textRule = css[css.IndexOf(".substeps .attempt-text", StringComparison.Ordinal)..].Split('\n')[0];
        Assert.DoesNotContain("anywhere", textRule, StringComparison.Ordinal);
        Assert.Contains("text-overflow: ellipsis", textRule, StringComparison.Ordinal);
    }

    [Fact]
    public void Issue_493_the_open_running_task_is_drawn_again_only_when_a_stage_or_chip_turns()
    {
        var r = RunNode("""
            const { stepsSignature } = await import('./pipeline.js');
            const steps = (state, cost) => ({ cost, stages: [{ id: 'merge', step: 'Merge', state: 'current', subSteps: [{ name: 'Recheck', state }] }] });
            console.log(JSON.stringify({ same: stepsSignature(steps('current', 1)) === stepsSignature(steps('current', 2)), turned: stepsSignature(steps('current')) !== stepsSignature(steps('done')) }));
            """);
        if (r is not { } v) return;
        Assert.True(v.GetProperty("same").GetBoolean());
        Assert.True(v.GetProperty("turned").GetBoolean());
    }

    internal static JsonElement? RunNode(string body, string? api = null)
    {
        var work = Path.Combine(Path.GetTempPath(), "autopilot-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "api.js"), api ??
                "export const calls = []; export const get = async () => ({}); export const post = async (url, body) => { calls.push({ url, body }); return {}; }; export const put = async () => ({});");
            foreach (var name in Directory.GetFiles(Path.GetDirectoryName(WwwrootFiles.FullPath("js/pipeline.js"))!, "*.js"))
            {
                if (Path.GetFileName(name) != "api.js") File.Copy(name, Path.Combine(work, Path.GetFileName(name)));
            }

            File.WriteAllText(Path.Combine(work, "check.mjs"), PipelineRunStepsTests.FakeDom + body);
            var info = new System.Diagnostics.ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = work, StandardOutputEncoding = System.Text.Encoding.UTF8 };
            info.ArgumentList.Add(Path.Combine(work, "check.mjs"));
            System.Diagnostics.Process process;
            try { process = System.Diagnostics.Process.Start(info)!; }
            catch (System.ComponentModel.Win32Exception) { return null; }
            using (process)
            {
                var error = process.StandardError.ReadToEndAsync();
                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                Assert.True(process.ExitCode == 0, error.Result);
                return JsonDocument.Parse(output).RootElement.Clone();
            }
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
    }

    private static readonly PipelineShape FullShape = new(true, false, false, false, false, false);

    [Fact]
    public void Task_1039_a_run_rejected_at_the_green_test_draws_only_what_ran_whatever_the_card_dots_say()
    {
        var runs = new[] { Run(1, AgentRunRoles.RedTest, 0), Run(2, AgentRunRoles.Builder, 2, 1), Run(3, AgentRunRoles.GreenTest, 4, ok: false) };
        // The harness rejected the run: the card has a rejected gate verdict, so Build is done and the Gate is red.
        var dots = PipelineSteps.Dots(new PipelineInput(TriageLabel: "agent-ready", HasRun: true, RunOutcome: "rejected", GateVerdict: "rejected"), FullShape);

        var stages = ByStep(PipelineSteps.WithDots(PipelineLiveSteps.StagesOf(runs, null, shape: FullShape, byPool: true), dots));

        Assert.Equal("problem", stages["Build"].State);
        Assert.Equal(["Red test:done", "Fix:done", "Green test:problem", "Review:pending"], Chips(stages["Build"]));
        Assert.Equal("pending", stages["Gate"].State);
        Assert.All(stages["Gate"].SubSteps, c => Assert.Equal("pending", c.State));
        Assert.Equal("pending", stages["Merge"].State);
    }

    [Fact]
    public void Task_1043_a_retry_that_has_stored_nothing_yet_starts_from_a_clean_attempt()
    {
        // The run before was rejected at the green test; the pool began a new run after it ended and has stored no step yet.
        var before = new[] { Run(1, AgentRunRoles.RedTest, 0), Run(2, AgentRunRoles.Builder, 2, 1), Run(3, AgentRunRoles.GreenTest, 4, ok: false) };

        var build = ByStep(PipelineLiveSteps.StagesOf(before, Slot("build", 61) with { Since = T0.AddMinutes(60) }, shape: FullShape, byPool: true))["Build"];

        var now = build.SubSteps.Where(c => c.Attempt == 2).Select(c => $"{c.Name}:{c.State}").ToArray();
        Assert.Equal(["Red test:current", "Fix:pending", "Green test:pending", "Review:pending"], now);
        Assert.Equal("current", build.State);
        Assert.Equal(["Red test:done", "Fix:done", "Green test:problem"], build.SubSteps.Where(c => c.Attempt == 1 && c.State != "pending").Select(c => $"{c.Name}:{c.State}"));
    }

    [Fact]
    public void Task_1043_Merge_stays_current_between_the_published_draft_and_its_record()
    {
        var runs = new[] { Run(1, AgentRunRoles.Builder, 0, 1), Run(2, AgentRunRoles.Approve, 3), Run(3, AgentRunRoles.DraftPr, 6) };

        var merge = ByStep(PipelineLiveSteps.StagesOf(runs, null))["Merge"];

        Assert.Equal("current", merge.State);
        Assert.Equal("done", merge.SubSteps.Single(c => c.Name == "Draft PR").State);
    }

    [Fact]
    public void Task_1010_a_gate_that_runs_shows_its_checks_and_no_Gate_row()
    {
        var runs = new[] { Run(1, AgentRunRoles.RedTest, 0), Run(2, AgentRunRoles.Builder, 2, 1), Run(3, AgentRunRoles.GreenTest, 4), Run(4, AgentRunRoles.Reviewer, 6, 1) };

        var approve = ByStep(PipelineLiveSteps.StagesOf(runs, Slot("approve", 30), shape: FullShape, byPool: true))["Gate"];

        Assert.Equal(["Builds:current", "Tests pass:pending", "Scope:pending", "Security:pending", "Evidence:pending"], Chips(approve));
    }

    [Fact]
    public void Task_1010_between_the_fix_and_the_green_test_the_green_test_is_the_one_that_runs()
    {
        var runs = new[] { Run(1, AgentRunRoles.RedTest, 0), Run(2, AgentRunRoles.Builder, 2, 1) };

        var build = ByStep(PipelineLiveSteps.StagesOf(runs, Slot("build", 30), shape: FullShape, byPool: true))["Build"];

        Assert.Equal(["Red test:done", "Fix:done", "Green test:current", "Review:pending"], Chips(build));
    }

    private static Dictionary<string, PipelineStage> Full(IReadOnlyList<AgentRunRecord> runs, PoolSlot? slot, IReadOnlyDictionary<string, GateCheckResult>? checks = null) =>
        ByStep(PipelineLiveSteps.StagesOf(runs, slot, shape: FullShape, byPool: true, gateChecks: checks));

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    public void Task_1010_the_fix_step_stored_under_its_step_id_is_the_one_Fix_chip(bool? ok)
    {
        var build = Full([Run(1, AgentRunRoles.RedTest, 0), Run(2, "fix", 2, 1, ok: ok)], Slot("build", 30))["Build"];

        Assert.Equal(["Red test:done", ok is null ? "Fix:current" : "Fix:done", ok is null ? "Green test:pending" : "Green test:current", "Review:pending"], Chips(build));
    }

    [Fact]
    public void Task_1010_a_Build_that_has_just_started_is_at_Red_test_and_claims_nothing_done()
    {
        var build = Full([], Slot("build", 1))["Build"];

        Assert.Equal(["Red test:current", "Fix:pending", "Green test:pending", "Review:pending"], Chips(build));
    }

    [Fact]
    public void Task_1010_a_step_the_run_has_moved_past_is_done()
    {
        var stages = Full([Run(1, AgentRunRoles.RedTest, 0), Run(2, "fix", 2, 1), Run(3, AgentRunRoles.GreenTest, 4), Run(4, AgentRunRoles.Reviewer, 6, 1, ok: null)], Slot("review round 1", 6));

        Assert.Equal("current", stages["Build"].State);
        Assert.Equal(["Red test:done", "Fix:done", "Green test:done", "Review:current"], Chips(stages["Build"]));
    }

    [Fact]
    public void Task_1010_the_gate_checks_turn_one_at_a_time_and_a_failed_one_is_red()
    {
        var gate = Run(5, AgentRunRoles.Approve, 10, ok: null);
        var passed = new GateCheckResult(true, []);
        var checks = new Dictionary<string, GateCheckResult> { ["Builds"] = passed };

        var running = Full([Run(1, AgentRunRoles.Builder, 0, 1), gate], null, checks)["Gate"];
        Assert.Equal(["Builds:done", "Tests pass:current", "Scope:pending", "Security:pending", "Evidence:pending"], Chips(running));

        checks = new() { ["Builds"] = passed, ["Tests pass"] = new(false, ["tests.pass", "tests.skips"]), ["Scope"] = passed, ["Security"] = passed, ["Evidence"] = passed };
        var failed = Full([Run(1, AgentRunRoles.Builder, 0, 1), Run(5, AgentRunRoles.Approve, 10, ok: false)], null, checks)["Gate"];
        Assert.Equal(["Builds:done", "Tests pass:problem", "Scope:done", "Security:done", "Evidence:done"], Chips(failed));
        Assert.Equal("problem", failed.State);
        // The failing chip names the failing rule, and every check lists its rules.
        Assert.Equal("Tests pass: tests.pass +1", failed.SubSteps[1].Label);
        Assert.All(failed.SubSteps, c => Assert.False(string.IsNullOrEmpty(c.Rules)));
        Assert.All(failed.SubSteps, c => Assert.Equal("code", c.By));
    }

    [Fact]
    public void Issue_582_a_gate_check_runs_only_between_its_start_and_its_result_and_the_gate_stays_current_between_checks()
    {
        var gate = Run(5, AgentRunRoles.Approve, 10, ok: null);
        var passed = new GateCheckResult(true, []);
        var checks = new Dictionary<string, GateCheckResult> { ["Builds"] = passed, ["Tests pass"] = passed };
        PipelineStage Gate(IReadOnlySet<string>? running, out IReadOnlyList<PipelineStage> all)
        {
            all = PipelineLiveSteps.StagesOf([Run(1, AgentRunRoles.Builder, 0, 1), gate], null, shape: FullShape, byPool: true, gateChecks: checks, gateRunning: running);
            return all.Single(s => s.Id == "approve");
        }

        // The base is built and tested after the branch's checks: nothing runs, and Scope is not shown as running.
        var between = Gate(new HashSet<string>(), out var live);
        Assert.Equal(["Builds:done", "Tests pass:done", "Scope:pending", "Security:pending", "Evidence:pending"], Chips(between));
        Assert.Equal("current", between.State);
        Assert.True(PipelineLiveSteps.IsLive(live));

        Assert.Equal(["Builds:done", "Tests pass:done", "Scope:current", "Security:pending", "Evidence:pending"], Chips(Gate(new HashSet<string> { "Scope" }, out _)));

        // A file with no start line (an older build) keeps the first check with no result as the running one.
        Assert.Equal(["Builds:done", "Tests pass:done", "Scope:current", "Security:pending", "Evidence:pending"], Chips(Gate(null, out _)));
    }

    [Fact]
    public void Issue_582_the_start_of_a_check_is_a_line_the_panel_reads_until_its_result_comes()
    {
        var folder = Directory.CreateTempSubdirectory("gate-checks-").FullName;
        try
        {
            Assert.Null(GateCheckLog.ReadRunning(folder));
            GateCheckLog.Add(folder, "Builds", true);
            Assert.Null(GateCheckLog.ReadRunning(folder));

            GateCheckLog.Start(folder, "Tests pass");
            Assert.Equal(["Tests pass"], GateCheckLog.ReadRunning(folder));
            Assert.DoesNotContain("Tests pass", GateCheckLog.Read(folder).Keys);

            GateCheckLog.Add(folder, "Tests pass", true);
            Assert.Empty(GateCheckLog.ReadRunning(folder)!);
            Assert.True(GateCheckLog.Read(folder)["Tests pass"].Passed);

            // The next gate round forgets both.
            GateCheckLog.Start(folder, "Scope");
            GateCheckLog.Reset(folder);
            Assert.Null(GateCheckLog.ReadRunning(folder));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void Task_1010_the_merge_rows_keep_their_order_and_turn_one_at_a_time()
    {
        AgentRunRecord[] Runs(bool? merge, bool? recheck = null, bool rechecking = false) => merge is null
            ? [Run(1, AgentRunRoles.Merge, 10, ok: null)]
            : rechecking || recheck is not null ? [Run(1, AgentRunRoles.Merge, 10), Run(2, AgentRunRoles.Recheck, 12, ok: recheck)] : [Run(1, AgentRunRoles.Merge, 10)];
        string[] Merge(AgentRunRecord[] runs) => Chips(Full(runs, Slot("merging", 10))["Merge"]);

        Assert.Equal(["Pool branch:current", "Recheck:pending", "Merged:pending"], Merge(Runs(null)));
        Assert.Equal(["Pool branch:done", "Recheck:current", "Merged:pending"], Merge(Runs(true, rechecking: true)));
        Assert.Equal(["Pool branch:done", "Recheck:done", "Merged:current"], Merge(Runs(true, recheck: true)));
        Assert.Equal(["Pool branch:done", "Recheck:done", "Merged:current"], Merge(Runs(true)));
    }

    [Fact]
    public void Issue_493_Merge_stays_current_while_the_pool_records_a_finished_merge()
    {
        PipelineDot[] card = [new("Merge", "pending", "merge")];
        var live = PipelineLiveSteps.StagesOf([Run(1, AgentRunRoles.Merge, 10), Run(2, AgentRunRoles.Recheck, 12)], Slot("merging", 10), shape: FullShape, byPool: true);

        Assert.Equal("current", ByStep(live)["Merge"].State);
        Assert.Equal(["current"], PipelineSteps.FollowRun(card, live).Select(d => d.State));
        // A merge that ended before the slot began this one is an earlier merge: the new one runs.
        Assert.Equal(["Pool branch:current"], Chips(Full([Run(1, AgentRunRoles.Merge, 10)], Slot("merging", 20))["Merge"]).Where(c => c.EndsWith(":current", StringComparison.Ordinal)));
    }

    [Fact]
    public void Task_1010_gate_check_results_are_read_back_and_a_new_round_forgets_them()
    {
        var folder = Directory.CreateTempSubdirectory("gate-checks-").FullName;
        try
        {
            GateCheckLog.Add(folder, "Builds", false, ["tests.build"]);
            GateCheckLog.Add(folder, "Builds", true);
            GateCheckLog.Add(folder, "Scope", false, ["scope.files", "paths.protected"]);
            var read = GateCheckLog.Read(folder);
            Assert.True(read["Builds"].Passed);
            Assert.Equal(["scope.files", "paths.protected"], read["Scope"].FailedRules);

            GateCheckLog.Reset(folder);
            Assert.Empty(GateCheckLog.Read(folder));

            // A file of an older build: Size and Paths are one check now, failed when either failed.
            File.WriteAllText(Path.Combine(folder, GateCheckLog.FileName), "Compile=passed\nTests=passed\nSize=passed\nPaths=failed\n");
            read = GateCheckLog.Read(folder);
            Assert.True(read["Builds"].Passed);
            Assert.True(read["Tests pass"].Passed);
            Assert.False(read["Scope"].Passed);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void Task_1010_the_list_dots_of_a_running_task_follow_the_panel()
    {
        // The card knows only that the task runs: Build is its current step.
        PipelineDot[] card = [new("Intake", "done", "intake"), new("Build", "current", "build"), new("Gate", "pending", "approve"), new("Merge", "pending", "merge")];
        var live = PipelineLiveSteps.StagesOf([Run(1, AgentRunRoles.Builder, 0, 1), Run(2, AgentRunRoles.Reviewer, 4, 1), Run(3, AgentRunRoles.Approve, 6, ok: null)], Slot("approve", 6), shape: FullShape, byPool: true);

        Assert.Equal(["done", "done", "current", "pending"], PipelineSteps.FollowRun(card, live).Select(d => d.State));
    }
}
