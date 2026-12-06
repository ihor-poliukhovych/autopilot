using System.Text.Json;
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
        var gate = new AgentRunRecord(2, "7", "pool-1", AgentRunRoles.Gate, null, 1, T0.AddMinutes(5), T0.AddMinutes(9), ok, TokenUsage.Zero, 0m, null, error, outcome, details);
        return ByStep(PipelineRunView.StagesOf([Run(1, AgentRunRoles.Implementer, 0, 1), gate], null))["Implement"];
    }

    [Theory]
    [InlineData("fixed-after-review", "fixed after review, 1 round", "the reviewer asked for changes; 1 fix round fixed them")]
    [InlineData("fixed-after-tests", "fixed after tests, 1 round", "the build or the tests failed on a clean checkout; 1 fix round fixed them")]
    public void A_gate_fixed_in_a_round_is_a_done_chip_with_a_note_and_does_not_fail_Implement(string outcome, string note, string hint)
    {
        var stage = GateStage(outcome, "1 round", ok: true);
        var gate = stage.SubSteps.Single(c => c.Name == "Gate");
        Assert.Equal("done", gate.State);
        Assert.Equal(note, gate.Note);
        Assert.Equal(hint, gate.Hint);
        Assert.NotEqual("problem", stage.State);
    }

    [Fact]
    public void A_gate_rejected_after_a_fix_round_is_a_problem_chip_with_the_first_finding_and_fails_Implement()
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
        var gate = GateStage(null, null, ok: true).SubSteps.Single(c => c.Name == "Gate");
        Assert.Null(gate.Note);
        Assert.Null(gate.Hint);
        Assert.Equal("done", gate.State);
    }

    [Fact]
    public void Stored_steps_become_chips_with_their_state_and_time_and_the_running_one_is_current()
    {
        var stages = ByStep(PipelineRunView.StagesOf([
            Run(1, AgentRunRoles.Triage, 0),
            Run(2, AgentRunRoles.Implementer, 2, 1, length: 5),
            Run(3, AgentRunRoles.Reviewer, 8, 1),
            Run(4, AgentRunRoles.Implementer, 10, 2, ok: false),
            Run(5, AgentRunRoles.Reviewer, 13, 2, ok: null),
        ], null));

        Assert.Equal(["Triage:done"], Chips(stages["Qualify"]));
        Assert.Equal(["Implementer 1:done", "Review 1:done", "Implementer 2:problem", "Review 2:current", "Gate:pending", "Publish:pending"], Chips(stages["Implement"]));
        Assert.Equal("5 min", stages["Implement"].SubSteps[0].Time);
        Assert.Equal(T0.AddMinutes(13), stages["Implement"].SubSteps[3].Since);
        Assert.Equal("current", stages["Implement"].State);
        Assert.Null(stages["Qualify"].State);
        Assert.Equal(["Waiting to merge:pending", "Merge into pool branch:pending"], Chips(stages["Merge"]));
        Assert.Equal(["Not run by the pool:off"], Chips(stages["Verify dev"]));
        Assert.Equal(["Not run by the pool:off"], Chips(stages["Verify prod"]));
    }

    [Fact]
    public void The_red_test_step_is_the_Red_Test_chip_of_Implement_before_the_implementer_and_a_skipped_one_shows_as_off()
    {
        var done = ByStep(PipelineRunView.StagesOf([
            Run(1, AgentRunRoles.Triage, 0),
            Run(2, AgentRunRoles.RedTest, 2),
            Run(3, AgentRunRoles.Implementer, 5, 1),
        ], null));
        Assert.Equal(["Red Test:done", "Implementer 1:done", "Review 1:pending", "Gate:pending", "Publish:pending"], Chips(done["Implement"]));

        // A skipped step ended with no result; its reason is in the error column and it is not a problem.
        var skipped = new AgentRunRecord(2, "7", "pool-1", AgentRunRoles.RedTest, null, 1, T0.AddMinutes(2), T0.AddMinutes(2), null, TokenUsage.Zero, null, null, "nothing testable");
        var stages = ByStep(PipelineRunView.StagesOf([Run(1, AgentRunRoles.Triage, 0), skipped, Run(3, AgentRunRoles.Implementer, 5, 1)], null));
        Assert.Equal("Red Test:off", Chips(stages["Implement"])[0]);
    }
    [Fact]
    public void A_second_attempt_numbers_its_chips_and_conflicts_publish_and_merge_are_shown()
    {
        var stages = ByStep(PipelineRunView.StagesOf([
            Run(1, AgentRunRoles.Implementer, 0, 1),
            Run(2, AgentRunRoles.Gate, 3, ok: false),
            Run(3, AgentRunRoles.Implementer, 5, 1, attempt: 2),
            Run(4, AgentRunRoles.Conflicts, 7, attempt: 2),
            Run(5, AgentRunRoles.Gate, 8, attempt: 2),
            Run(6, AgentRunRoles.Publish, 9, attempt: 2),
            Run(7, AgentRunRoles.Merge, 10, attempt: 2),
        ], null));

        Assert.Equal(["Implementer 1:done", "Gate:problem", "Implementer 1 (attempt 2):done", "Conflicts (attempt 2):done", "Gate (attempt 2):done", "Publish (attempt 2):done"],
            Chips(stages["Implement"]));
        Assert.Equal(["Waiting to merge:done", "Merge into pool branch:done"], Chips(stages["Merge"]));
    }

    [Fact]
    public void Without_stored_steps_the_pool_slot_lights_its_stage_and_the_steps_before_it_are_done()
    {
        var gate = ByStep(PipelineRunView.StagesOf([], Slot(PoolStages.Gate, 9)));
        Assert.Equal(["Triage:done"], Chips(gate["Qualify"]));
        Assert.Equal(["Implementer 1:done", "Review 1:done", "Gate:current", "Publish:pending"], Chips(gate["Implement"]));
        Assert.Equal(T0.AddMinutes(9), gate["Implement"].SubSteps[2].Since);

        var review = ByStep(PipelineRunView.StagesOf([], Slot(PoolStages.Reviewer(2), 9)));
        Assert.Equal(["Implementer 1:done", "Review 1:done", "Review 2:current", "Gate:pending", "Publish:pending"], Chips(review["Implement"]));

        var waiting = ByStep(PipelineRunView.StagesOf([], Slot(PoolStages.MergeWait, 20)));
        Assert.Equal(["Waiting to merge:current", "Merge into pool branch:pending"], Chips(waiting["Merge"]));
        Assert.All(waiting["Implement"].SubSteps, x => Assert.Equal("done", x.State));
        Assert.Equal("current", waiting["Merge"].State);

        var merging = ByStep(PipelineRunView.StagesOf([], Slot(PoolStages.Merging, 21)));
        Assert.Equal(["Waiting to merge:done", "Merge into pool branch:current"], Chips(merging["Merge"]));
    }

    [Fact]
    public void A_waiting_to_merge_slot_is_added_after_the_stored_steps_and_a_running_record_is_not_doubled()
    {
        var waiting = ByStep(PipelineRunView.StagesOf([Run(1, AgentRunRoles.Implementer, 0, 1), Run(2, AgentRunRoles.Publish, 4)], Slot(PoolStages.MergeWait, 6)));
        Assert.Equal(["Waiting to merge:current", "Merge into pool branch:pending"], Chips(waiting["Merge"]));

        var running = ByStep(PipelineRunView.StagesOf([Run(1, AgentRunRoles.Implementer, 0, 1, ok: null)], Slot(PoolStages.Implementer, 0)));
        Assert.Equal(["Implementer 1:current", "Review 1:pending", "Gate:pending", "Publish:pending"], Chips(running["Implement"]));
    }

    [Fact]
    // Task 565: the Pool page chip shows the slice the implementer works on.
    public void A_slice_stage_shows_slice_k_of_n_and_its_title_on_the_implementer_chip()
    {
        var stage = PoolStages.Slice(Autopilot.Core.Prompts.PromptLibrary.SliceLabel(2, 4, "Filter the list by state"));
        Assert.Equal("implementer, slice 2 of 4: Filter the list by state", stage);

        // An older pool stores no step: the slot's stage alone makes the chip.
        var slotOnly = ByStep(PipelineRunView.StagesOf([], Slot(stage, 9)));
        Assert.Equal(["Implementer (slice 2 of 4: Filter the list by state):current", "Review 1:pending", "Gate:pending", "Publish:pending"], Chips(slotOnly["Implement"]));
        Assert.Equal(T0.AddMinutes(9), slotOnly["Implement"].SubSteps[0].Since);
        Assert.Equal(["Triage:done"], Chips(slotOnly["Qualify"]));

        // The pool stores a running implementer round per slice: that chip names the slice too.
        var stored = ByStep(PipelineRunView.StagesOf([
            Run(1, AgentRunRoles.Triage, 0),
            Run(2, AgentRunRoles.Implementer, 2, 1),
            Run(3, AgentRunRoles.Implementer, 5, 2, ok: null),
        ], Slot(stage, 5)));
        Assert.Equal(["Implementer 1:done", "Implementer 2 (slice 2 of 4: Filter the list by state):current", "Review 1:pending", "Gate:pending", "Publish:pending"], Chips(stored["Implement"]));
    }

    [Theory]
    [InlineData(1, 1, "Only slice")]
    [InlineData(6, 6, "Show the current slice of a long slice plan on the Pool page and in the run log, with its title kept whole: (with a colon) and brackets [x] even when it is far longer than the chip")]
    public void A_slice_stage_keeps_the_whole_title_for_one_slice_and_a_long_title(int number, int count, string title)
    {
        var stage = PoolStages.Slice(Autopilot.Core.Prompts.PromptLibrary.SliceLabel(number, count, title));

        var slotOnly = ByStep(PipelineRunView.StagesOf([], Slot(stage, 3)));
        Assert.Equal($"Implementer (slice {number} of {count}: {title}):current", Chips(slotOnly["Implement"])[0]);

        var stored = ByStep(PipelineRunView.StagesOf([Run(1, AgentRunRoles.Implementer, 0, number, ok: null)], Slot(stage, 0)));
        Assert.Equal($"Implementer {number} (slice {number} of {count}: {title}):current", Chips(stored["Implement"])[0]);
        Assert.Equal("current", stored["Implement"].State);
    }

    [Fact]
    public void A_task_that_never_ran_shows_pending_chips_and_no_verify_note()
    {
        var stages = ByStep(PipelineRunView.StagesOf([], null));
        Assert.Equal(["Triage:pending"], Chips(stages["Qualify"]));
        Assert.All(stages["Implement"].SubSteps, x => Assert.Equal("pending", x.State));
        Assert.Empty(stages["Verify dev"].SubSteps);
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

        var (_, body) = await ui.GetAsync("/api/projects/demo/tasks/7/steps");

        Assert.True(body.GetProperty("live").GetBoolean());
        var merge = body.GetProperty("stages").EnumerateArray().Single(s => s.GetProperty("step").GetString() == "Merge");
        Assert.Equal("current", merge.GetProperty("state").GetString());
        Assert.Equal("Waiting to merge", merge.GetProperty("subSteps")[0].GetProperty("name").GetString());

        var (_, idle) = await ui.GetAsync("/api/projects/demo/tasks/8/steps");
        Assert.False(idle.GetProperty("live").GetBoolean());
    }

    [Fact]
    public void The_stepper_takes_the_live_stages_pulses_the_current_chip_and_shows_times()
    {
        var r = RunNode("""
            const { detailPanel } = await import('./pipeline.js');
            const card = { detail: { meta: [], result: '-', note: '-' }, dots: [],
              stages: [{ step: 'Qualify', state: 'done', subSteps: [] }, { step: 'Implement', state: 'pending', subSteps: [{ name: 'Implementer 1', state: 'pending' }] }, { step: 'Verify dev', state: 'pending', subSteps: [] }] };
            const steps = { live: true, log: [], cost: { total: 'n/a', rows: [] }, stages: [
              { step: 'Implement', state: 'current', subSteps: [{ name: 'Implementer 1', state: 'done', time: '5 min' }, { name: 'Review 1', state: 'current', since: new Date(Date.now() - 120000).toISOString() }] },
              { step: 'Verify dev', state: null, subSteps: [{ name: 'Not run by the pool', state: 'off' }] }] };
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
        Assert.Contains("Implement:stage current", stages);
        Assert.Contains("Qualify:stage done", stages);
        var chips = v.GetProperty("chips").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Contains(chips, c => c.StartsWith("Implementer 1", StringComparison.Ordinal) && c.Contains("5 min", StringComparison.Ordinal) && c.EndsWith("sub done", StringComparison.Ordinal));
        Assert.Contains(chips, c => c.StartsWith("Review 1", StringComparison.Ordinal) && c.Contains("2 min", StringComparison.Ordinal) && c.Contains("current", StringComparison.Ordinal) && c.Contains("pulse", StringComparison.Ordinal));
        Assert.Contains(chips, c => c.StartsWith("Not run by the pool", StringComparison.Ordinal) && c.EndsWith("sub off", StringComparison.Ordinal));
    }

    [Fact]
    public void A_stage_shows_short_model_names_once_and_the_roles_in_the_tooltip()
    {
        var r = RunNode("""
            const { stageModelText, stageModelTitle } = await import('./pipeline.js');
            const same = [{ stage: 'Implement', role: 'implementer', model: 'claude-opus-5-5' }, { stage: 'Implement', role: 'reviewer', model: 'claude-opus-5-5' }];
            const mixed = [{ stage: 'Implement', role: 'implementer', model: 'claude-sonnet-5-5' }, { stage: 'Implement', role: 'reviewer', model: 'claude-opus-5-5' }, { stage: 'Qualify', role: 'triage', model: null }];
            console.log(JSON.stringify({ same: stageModelText(same, 'Implement'), mixed: stageModelText(mixed, 'Implement'), dflt: stageModelText(mixed, 'Qualify'),
              title: stageModelTitle(mixed, 'Implement'), none: stageModelText(mixed, 'Merge') }));
            """);
        if (r is not { } v) return;
        Assert.Equal("Opus 5.5", v.GetProperty("same").GetString());
        Assert.Equal("Sonnet 5.5 · Opus 5.5", v.GetProperty("mixed").GetString());
        Assert.Equal("default model", v.GetProperty("dflt").GetString());
        Assert.Equal("implementer: claude-sonnet-5-5 · reviewer: claude-opus-5-5", v.GetProperty("title").GetString());
        Assert.Equal("", v.GetProperty("none").GetString());
    }

    [Fact]
    // Owner, 30 Nov: a sub-step is shown once; a retry that passed turns the red chip green.
    public void A_retried_sub_step_is_one_chip_with_the_latest_state_and_the_attempt_mark()
    {
        var r = RunNode("""
            const { detailPanel } = await import('./pipeline.js');
            const card = { detail: { meta: [], result: '-', note: '-' }, dots: [], stages: [{ step: 'Implement', state: 'pending', subSteps: [] }] };
            const steps = { live: true, log: [], cost: { total: 'n/a', rows: [] }, stages: [{ step: 'Implement', state: 'current', subSteps: [
              { name: 'Implementer 1', state: 'done', time: '5 min' }, { name: 'Gate', state: 'problem', time: '2 min' },
              { name: 'Implementer 1 (attempt 2)', state: 'done', time: '14 min' }, { name: 'Review 1 (attempt 2)', state: 'problem', time: '26 s' },
              { name: 'Review 1 (attempt 2)', state: 'done', time: '43 s' }, { name: 'Gate (attempt 2)', state: 'done', time: '3 min' }, { name: 'Publish', state: 'pending' }] }] };
            const panel = detailPanel('k', { id: 7, title: 't' }, card, { tab: 'progress' }, () => {}, [], async () => {}, steps);
            const chips = find(panel, e => e.tag === 'li' && has(e, 'sub'));
            console.log(JSON.stringify(chips.map(c => ({ text: text(c), cls: [...c.set].join(' '), title: c.attrs.title }))));
            """);
        if (r is not { } v) return;
        var chips = v.EnumerateArray().Select(c => (Text: c.GetProperty("text").GetString()!, Cls: c.GetProperty("cls").GetString()!, Title: c.GetProperty("title").GetString()!)).ToArray();
        Assert.Equal(4, chips.Length);
        Assert.StartsWith("Implementer 1 ×2", chips[0].Text, StringComparison.Ordinal);
        Assert.Contains("done", chips[0].Cls, StringComparison.Ordinal);
        Assert.Equal("Implementer 1 (attempt 2) 14 min", chips[0].Title);
        Assert.StartsWith("Gate ×2", chips[1].Text, StringComparison.Ordinal);
        Assert.Contains("done", chips[1].Cls, StringComparison.Ordinal);
        Assert.StartsWith("Review 1 ×2", chips[2].Text, StringComparison.Ordinal);
        Assert.Contains("done", chips[2].Cls, StringComparison.Ordinal);
        Assert.StartsWith("Publish", chips[3].Text, StringComparison.Ordinal);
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
}
