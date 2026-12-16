using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;

namespace Autopilot.Web.Tests;

/// <summary>The Pipeline and Pool pages read the step and status of a task run from the run model (ADR 0202, #603 slice 2).</summary>
public sealed class RunModelPagesTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UtcNow.AddMinutes(-30);
    private const int LivePid = 4343;

    private static async Task<UiFixture> ProjectAsync()
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "One", body = "Do it." });
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "Two", body = "Do it." });
        return ui;
    }

    private static PipelineRunStore Runs(UiFixture ui) => new(ui.Workspace, "demo");

    private static PipelineRun RunAt(PipelineRunStore store, string task, params RunState[] path) => RunAtTime(store, task, T0, path);

    private static PipelineRun RunAtTime(PipelineRunStore store, string task, DateTimeOffset at, params RunState[] path)
    {
        var run = store.CreateForAttempt(task, "pool-1", at);
        foreach (var state in path)
        {
            run = store.Transition(run.Id, state, at.AddMinutes(1));
        }

        return run;
    }

    private static void LivePool(UiFixture ui, string task)
    {
        var state = new PoolStateStore(ui.Workspace, "demo");
        state.SetSlot(task, "running", "slot 1", T0);
        state.Beat(LivePid, DateTimeOffset.UtcNow);
        ui.AliveProcesses.Add(LivePid);
    }

    private static async Task<JsonElement> CardAsync(UiFixture ui, string task)
    {
        var (_, body) = await ui.GetAsync("/api/projects/demo/tasks");
        return body.GetProperty("cards").GetProperty(task);
    }

    private static string[] DotStates(JsonElement card) => [.. card.GetProperty("dots").EnumerateArray().Select(d => d.GetProperty("state").GetString()!)];

    [Fact]
    public async Task A_live_run_gives_the_dots_from_its_stored_step()
    {
        await using var ui = await ProjectAsync();
        RunAt(Runs(ui), "1", RunState.Triaging, RunState.Triaged, RunState.Building, RunState.Approving);
        LivePool(ui, "1");

        var card = await CardAsync(ui, "1");

        var dots = DotStates(card);
        Assert.Equal(["done", "done", "done", "current", "pending", "pending", "pending"], dots[..7]);
        Assert.False(card.GetProperty("actionDue").GetBoolean());
    }

    [Fact]
    public async Task A_run_whose_slot_waits_under_a_live_pool_is_live_at_its_step_not_stopped()
    {
        await using var ui = await ProjectAsync();
        RunAt(Runs(ui), "1", RunState.Triaging, RunState.Triaged, RunState.Building, RunState.Approving, RunState.WaitingToMerge);
        var state = new PoolStateStore(ui.Workspace, "demo");
        state.SetSlot("1", "waiting", "waiting for the merge lock", T0);
        state.Beat(LivePid, DateTimeOffset.UtcNow);
        ui.AliveProcesses.Add(LivePid);

        var card = await CardAsync(ui, "1");

        Assert.Equal(["done", "done", "done", "done", "current"], DotStates(card)[..5]);
        Assert.DoesNotContain("stopped", DotStates(card));
        var (_, status) = await ui.GetAsync("/api/projects/demo/pool/status");
        Assert.Equal("WaitingToMerge", Assert.Single(status.GetProperty("slots").EnumerateArray()).GetProperty("run").GetString());
    }

    [Fact]
    public async Task A_stopped_run_shows_as_stopped_at_its_step_and_says_why()
    {
        await using var ui = await ProjectAsync();
        var store = Runs(ui);
        var run = RunAt(store, "1", RunState.Triaging, RunState.Triaged, RunState.Building);
        store.Transition(run.Id, RunState.Stopped, T0.AddMinutes(5), null, "Stopped: the pool run was cancelled.");

        var card = await CardAsync(ui, "1");

        Assert.Equal(["done", "done", "stopped", "pending"], DotStates(card)[..4]);
        Assert.Equal("Stopped: Stopped: the pool run was cancelled.", card.GetProperty("status").GetProperty("text").GetString());
    }

    [Fact]
    public async Task A_run_that_has_not_ended_when_the_pool_is_gone_is_not_shown_as_running()
    {
        await using var ui = await ProjectAsync();
        RunAt(Runs(ui), "1", RunState.Triaging, RunState.Triaged, RunState.Building);
        // The slot is left behind and the pool has no heartbeat: nothing works on the run.
        new PoolStateStore(ui.Workspace, "demo").SetSlot("1", "running", "slot 1", T0);

        var (_, list) = await ui.GetAsync("/api/projects/demo/tasks");
        var card = list.GetProperty("cards").GetProperty("1");

        Assert.Equal(["done", "done", "stopped"], DotStates(card)[..3]);
        Assert.Contains("pool stopped", card.GetProperty("status").GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Empty(list.GetProperty("poolRunning").EnumerateObject());
    }

    [Fact]
    public async Task A_retry_shows_the_new_run_and_not_the_steps_of_the_attempt_before_as_current()
    {
        await using var ui = await ProjectAsync();
        var store = Runs(ui);
        var first = RunAt(store, "1", RunState.Triaging, RunState.Triaged, RunState.Building, RunState.Approving);
        store.Transition(first.Id, RunState.Parked, T0.AddMinutes(10), null, "Parked: gate rejected.");
        var agents = new AgentRunStore(ui.Workspace, "demo");
        var step = agents.Start("1", AgentRunRoles.Builder, 1, 1, "pool-1", T0.AddMinutes(2));
        agents.Finish(step, T0.AddMinutes(8), true, TokenUsage.Zero, 0.01m, null, null);
        RunAtTime(store, "1", T0.AddMinutes(12));
        LivePool(ui, "1");

        var card = await CardAsync(ui, "1");
        var (_, steps) = await ui.GetAsync("/api/projects/demo/tasks/1/steps");

        Assert.Equal(["current", "pending", "pending"], DotStates(card)[..3]);
        var build = steps.GetProperty("stages").EnumerateArray().First(s => s.GetProperty("id").GetString() == "build");
        Assert.DoesNotContain(build.GetProperty("subSteps").EnumerateArray(), c => c.GetProperty("state").GetString() == "done");
    }

    [Fact]
    public async Task The_pool_page_shows_the_slot_a_dead_pool_left_with_the_stored_state_of_its_run()
    {
        await using var ui = await ProjectAsync();
        RunAt(Runs(ui), "1", RunState.Triaging, RunState.Triaged, RunState.Building);
        new PoolStateStore(ui.Workspace, "demo").SetSlot("1", "running", "slot 1", T0);

        var (_, status) = await ui.GetAsync("/api/projects/demo/pool/status");

        var slot = Assert.Single(status.GetProperty("slots").EnumerateArray());
        Assert.NotEqual("running", slot.GetProperty("state").GetString());
        Assert.Equal("Stopped", slot.GetProperty("run").GetString());
    }

    [Fact]
    public async Task The_pool_page_gives_a_running_slot_the_state_of_its_run()
    {
        await using var ui = await ProjectAsync();
        RunAt(Runs(ui), "1", RunState.Triaging, RunState.Triaged, RunState.Building, RunState.Approving);
        LivePool(ui, "1");

        var (_, status) = await ui.GetAsync("/api/projects/demo/pool/status");

        var slot = Assert.Single(status.GetProperty("slots").EnumerateArray());
        Assert.Equal("running", slot.GetProperty("state").GetString());
        Assert.Equal("Approving", slot.GetProperty("run").GetString());
    }

    [Fact]
    public async Task A_task_with_no_run_row_keeps_the_dots_derived_before_the_run_model()
    {
        await using var ui = await ProjectAsync();
        RunAt(Runs(ui), "2", RunState.Triaging); // another task has a run; task 1 has none

        var card = await CardAsync(ui, "1");

        Assert.Equal(["current", "pending", "pending", "pending", "pending", "pending", "pending"], DotStates(card)[..7]);
    }

    [Theory]
    [InlineData(RunState.Done)]
    [InlineData(RunState.Parked)]
    [InlineData(RunState.NeedsHuman)]
    [InlineData(RunState.Built)]
    public async Task A_run_that_ended_its_attempt_leaves_the_dots_derived_from_the_task(RunState end)
    {
        await using var ui = await ProjectAsync();
        var store = Runs(ui);
        RunState[] path = end switch
        {
            RunState.NeedsHuman => [RunState.Triaging, RunState.NeedsHuman],
            RunState.Built => [RunState.Triaging, RunState.Triaged, RunState.Building, RunState.Built],
            _ => [RunState.Triaging, RunState.Triaged, RunState.Building, RunState.Approving, end],
        };
        RunAt(store, "1", path);
        RunAt(store, "2", RunState.Triaging); // a task with a run in flight, so the lists are not all derived

        var ended = DotStates(await CardAsync(ui, "1"));

        var noRun = new UiFixture();
        await noRun.CreateProjectAsync();
        await noRun.PostAsync("/api/projects/demo/tasks", new { title = "One", body = "Do it." });
        var derived = DotStates(await CardAsync(noRun, "1"));
        await noRun.DisposeAsync();

        Assert.Equal(derived, ended);
    }
}
