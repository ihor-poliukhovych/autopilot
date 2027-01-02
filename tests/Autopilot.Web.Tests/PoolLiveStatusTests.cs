using System.Diagnostics;
using System.Text.Json;
using Autopilot.Core.Pool;

namespace Autopilot.Web.Tests;

/// <summary>The Working now block: the status API fields, the stage line and the one-sentence summary (js/poolstatus.js run in Node).</summary>
public sealed class PoolLiveStatusTests
{
    private static JsonElement? Eval(string expression)
    {
        var module = new Uri(WwwrootFiles.FullPath("js/poolstatus.js")).AbsoluteUri;
        var script = $"import * as m from '{module}'; console.log(JSON.stringify({expression}));";
        ProcessStartInfo info = new("node") { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add("--input-type=module");
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add(script);
        Process? started;
        try { started = Process.Start(info); }
        catch (System.ComponentModel.Win32Exception) { return null; }

        using var process = started ?? throw new InvalidOperationException("node did not start");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return JsonDocument.Parse(output).RootElement.Clone();
    }

    private const string Now = "new Date('2026-11-28T12:17:00Z')";

    private static string? Line(string slotJson)
    {
        var r = Eval($"m.stageLine({slotJson}, {Now})");
        return r?.GetString();
    }

    private static string? Sentence(string statusJson)
    {
        var r = Eval($"m.summarySentence({statusJson})");
        return r?.GetString();
    }

    [Fact]
    public async Task The_status_api_says_what_a_gate_slot_runs_and_for_how_long()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var state = new PoolStateStore(ui.Workspace, "demo");
        var now = DateTimeOffset.UtcNow;
        state.Beat(Environment.ProcessId, now);
        state.SetSlot("1", "running", "slot 1", now.AddMinutes(-50));
        state.SetStage("1", PoolStages.Approve, 1, now.AddMinutes(-45));
        state.SetStep("1", new Autopilot.Core.Facts.GateStepNote("test", now.AddMinutes(-42).AddSeconds(-5), 120));
        state.SetSlot("2", "running", "slot 2", now.AddMinutes(-3));

        var (_, body) = await ui.GetAsync("/api/projects/demo/pool/status");
        var slots = body.GetProperty("slots").EnumerateArray().ToList();

        Assert.Equal("approve: test, 42 min (timeout 120 min)", slots.Single(s => s.GetProperty("id").GetString() == "1").GetProperty("stepText").GetString());
        Assert.Equal(JsonValueKind.Null, slots.Single(s => s.GetProperty("id").GetString() == "2").GetProperty("stepText").ValueKind);
    }

    [Fact]
    public async Task The_status_api_returns_the_plan_only_in_strict_overlap_mode()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var state = new PoolStateStore(ui.Workspace, "demo");
        state.SavePlan(new PoolPlan(
            [new PoolPlanTask("1", 0, null, null, []), new PoolPlanTask("2", 1, "1", "waits for #1: both change PoolTasks.cs", ["PoolTasks.cs"])],
            [["1"], ["2"]], DateTimeOffset.UtcNow));

        var (_, off) = await ui.GetAsync("/api/projects/demo/pool/status");
        Assert.Equal(JsonValueKind.Null, off.GetProperty("plan").ValueKind); // the default mode is off

        var path = Autopilot.Core.Config.ConfigLoader.ConfigPath(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var pool = root["pool"] as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
        root["pool"] = pool;
        pool["overlap"] = "strict";
        File.WriteAllText(path, root.ToJsonString());

        var (_, strict) = await ui.GetAsync("/api/projects/demo/pool/status");
        var plan = strict.GetProperty("plan");
        Assert.Equal(["1", "2"], plan.GetProperty("order").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(2, plan.GetProperty("waves").GetArrayLength());
        Assert.Equal("waits for #1: both change PoolTasks.cs", plan.GetProperty("tasks")[1].GetProperty("reason").GetString());
    }

    [Fact]
    public void The_stage_line_names_the_gate_step()
    {
        if (Eval("1") is null)
        {
            return; // no node on this machine
        }

        Assert.Equal("#5 Title: approve: test, attempt 1", Line("{id:'5',title:'Title',stage:'approve',attempt:1,step:{name:'test'}}"));
    }

    [Fact]
    public async Task The_status_api_returns_stage_attempt_stage_start_and_total_start_for_each_slot()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var state = new PoolStateStore(ui.Workspace, "demo");
        state.Beat(Environment.ProcessId, DateTimeOffset.UtcNow);
        var start = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        state.SetSlot("1", "running", "slot 1", start);
        state.SetStage("1", "review round 2", 1, start.AddMinutes(13));

        var (_, body) = await ui.GetAsync("/api/projects/demo/pool/status");
        var slot = body.GetProperty("slots").EnumerateArray().Single();
        Assert.Equal("review round 2", slot.GetProperty("stage").GetString());
        Assert.Equal(1, slot.GetProperty("attempt").GetInt32());
        Assert.Equal(start.AddMinutes(13), slot.GetProperty("stageSince").GetDateTimeOffset());
        Assert.Equal(start, slot.GetProperty("since").GetDateTimeOffset());
    }

    [Fact]
    public void Stage_line_reads_number_title_stage_attempt_and_both_elapsed_times()
    {
        Assert.Equal("#12 Title: review round 2, attempt 1, 4 min in this stage, 17 min total",
            Line("{ id: '12', title: 'Title', state: 'running', stage: 'review round 2', attempt: 1, stageSince: '2026-11-28T12:13:00Z', since: '2026-11-28T12:00:00Z' }"));
    }

    [Theory]
    [InlineData("triage")]
    [InlineData("build")]
    [InlineData("review round 3")]
    [InlineData("approve")]
    [InlineData("waiting to merge")]
    [InlineData("merging")]
    public void Stage_line_shows_each_stage(string stage)
    {
        Assert.Equal($"#5 T: {stage}, attempt 2, 1 min in this stage, 17 min total",
            Line($"{{ id: '5', title: 'T', state: 'running', stage: '{stage}', attempt: 2, stageSince: '2026-11-28T12:16:00Z', since: '2026-11-28T12:00:00Z' }}"));
    }

    [Fact]
    public void A_missing_stage_falls_back_to_working_and_missing_times_are_left_out()
    {
        Assert.Equal("#7 Old: working", Line("{ id: '7', title: 'Old', state: 'running', stage: null, attempt: null, stageSince: null, since: null }"));
        Assert.Equal("#7 Old: working, 17 min total", Line("{ id: '7', title: 'Old', state: 'running', since: '2026-11-28T12:00:00Z' }"));
    }

    [Fact]
    public void Elapsed_time_is_less_than_a_minute_minutes_or_hours()
    {
        Assert.Equal("#1 A: approve, less than 1 min in this stage, 1 h 17 min total",
            Line("{ id: '1', title: 'A', stage: 'approve', stageSince: '2026-11-28T12:16:30Z', since: '2026-11-28T11:00:00Z' }"));
    }

    [Fact]
    public void Summary_counts_running_tasks_merged_tasks_and_says_nothing_needs_you()
    {
        Assert.Equal("Running: 2 tasks; 5 merged; nothing needs you right now",
            Sentence("{ status: 'Running', progress: { done: 5 }, parked: [], slots: [{ state: 'running' }, { state: 'running' }, { state: 'waiting' }] }"));
        Assert.Equal("Running: 1 task; none merged yet; nothing needs you right now",
            Sentence("{ status: 'Running', parked: [], slots: [{ state: 'running' }] }"));
    }

    [Fact]
    public void Summary_names_the_tasks_that_need_you()
    {
        Assert.Equal("Running: 1 task; 2 merged; 1 task needs you",
            Sentence("{ status: 'Running', progress: { done: 2 }, parked: [{}], slots: [{ state: 'running' }] }"));
        Assert.Equal("Running: 1 task; 2 merged; 3 tasks need you",
            Sentence("{ status: 'Running', progress: { done: 2 }, parked: [{}, {}, {}], slots: [{ state: 'running' }] }"));
    }

    [Fact]
    public void Summary_for_a_paused_pool_says_paused()
    {
        Assert.Equal("Paused; 1 merged; nothing needs you right now",
            Sentence("{ status: 'Running', pause: { reason: 'x' }, progress: { done: 1 }, parked: [], slots: [] }"));
    }

    [Fact]
    public void Summary_for_an_idle_or_finished_pool()
    {
        Assert.Equal("Idle: no task is running; none merged yet; nothing needs you right now",
            Sentence("{ status: 'Planned', parked: [], slots: [] }"));
        Assert.Equal("Idle: no task is running; 2 merged; 1 task needs you",
            Sentence("{ status: 'Running', progress: { done: 2 }, parked: [{}], slots: [{ state: 'waiting' }] }"));
        Assert.Equal("Finished; 5 merged; nothing needs you right now",
            Sentence("{ status: 'Done', progress: { done: 5 }, parked: [], slots: [] }"));
    }

    [Fact]
    public void Working_now_block_is_drawn_from_the_same_status_and_waiting_slots_are_not_work()
    {
        var js = WwwrootFiles.Read("js/pool.js");
        Assert.Contains("workingSlots(status)", js);
        Assert.Contains("No task is running right now.", js);
        Assert.Contains("summarySentence(status)", js);
        Assert.DoesNotContain("/pool/live", js);
        var working = Eval("m.workingSlots({ slots: [{ id: '1', state: 'running' }, { id: '2', state: 'waiting' }] }).map(s => s.id)");
        if (working is null) return;
        Assert.Equal(["1"], working.Value.EnumerateArray().Select(e => e.GetString()!));
    }
}
