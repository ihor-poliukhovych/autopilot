using Autopilot.Core;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;

namespace Autopilot.Web.Tests;

/// <summary>What the Pipeline table of the GoOps look (#571) needs from the server: each task's cost and its pool slot.</summary>
public sealed class PipelineDesignServerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Each_card_carries_its_task_cost_or_none()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "One", body = "Do it." });
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "Two", body = "Do it." });
        var store = new AgentRunStore(ui.Workspace, "demo");
        var a = store.Start("1", AgentRunRoles.Triage, null, null, null, T0);
        store.Finish(a, T0.AddMinutes(1), true, TokenUsage.Zero, 1.25m, null, null);
        var b = store.Start("1", AgentRunRoles.Implementer, 1, 1, null, T0.AddMinutes(1));
        store.Finish(b, T0.AddMinutes(2), true, TokenUsage.Zero, 6.6m, null, null);
        var c = store.Start("1", AgentRunRoles.Reviewer, 1, 1, null, T0.AddMinutes(2));
        store.Finish(c, T0.AddMinutes(3), true, TokenUsage.Zero, null, null, null);

        var (_, body) = await ui.GetAsync("/api/projects/demo/tasks");

        var cards = body.GetProperty("cards");
        Assert.Equal("$7.85", cards.GetProperty("1").GetProperty("cost").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, cards.GetProperty("2").GetProperty("cost").ValueKind);
    }

    [Theory]
    [InlineData(0.004, "$0.00")]
    [InlineData(1.0, "$1.00")]
    [InlineData(7.854, "$7.85")]
    [InlineData(17.4, "$17")]
    public void Money_reads_like_the_GoOps_list(double amount, string expected) =>
        Assert.Equal(expected, PipelineRunView.Money((decimal)amount));

    [Fact]
    public async Task A_running_pool_task_names_its_slot()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "One", body = "Do it." });
        var state = new PoolStateStore(ui.Workspace, "demo");
        state.SetSlot("1", "running", "slot 2", T0);
        state.SetStage("1", PoolStages.Gate, 1, T0.AddMinutes(4));
        state.Beat(4242, DateTimeOffset.UtcNow); // a live pool owns the slot (#575)
        ui.AliveProcesses.Add(4242);

        var (_, body) = await ui.GetAsync("/api/projects/demo/tasks");

        var one = body.GetProperty("poolRunning").GetProperty("1");
        Assert.Equal("gate", one.GetProperty("stage").GetString());
        Assert.Equal("slot 2", one.GetProperty("slot").GetString());
    }
}
