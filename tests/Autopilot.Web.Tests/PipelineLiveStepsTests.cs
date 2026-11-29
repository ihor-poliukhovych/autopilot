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
              chips: chips.map(e => `${text(e)}|${[...e.set].join(' ')}`),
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
