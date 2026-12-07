using System.Net;
using Autopilot.Core;
using Autopilot.Core.Runs;

namespace Autopilot.Web.Tests;

/// <summary>GET /api/projects/{key}/insights reads the stored steps of the project (task 217).</summary>
public sealed class InsightsApiTests
{
    private const string Url = "/api/projects/demo/insights";

    [Fact]
    public async Task A_project_without_runs_has_zero_totals()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, view) = await ui.GetAsync(Url);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(0, view.GetProperty("total").GetProperty("calls").GetInt32());
        Assert.Equal(0, view.GetProperty("tasks").GetArrayLength());
    }

    [Fact]
    public async Task The_quality_list_has_seven_metrics_with_definitions_and_an_empty_project_has_none_available()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (_, view) = await ui.GetAsync(Url);

        var quality = view.GetProperty("quality").EnumerateArray().ToList();
        Assert.Equal(
            ["merged-per-week", "waiting-for-person", "diff-size", "restarts", "person-agrees-with-gate", "merges-without-review", "cost-per-merged-task"],
            quality.Select(m => m.GetProperty("id").GetString()!));
        Assert.All(quality, m =>
        {
            Assert.False(string.IsNullOrWhiteSpace(m.GetProperty("definition").GetString()));
            Assert.False(m.GetProperty("available").GetBoolean());
            Assert.False(m.GetProperty("warn").GetBoolean());
            Assert.True(m.TryGetProperty("threshold", out _));
        });
    }

    [Fact]
    public async Task Stored_steps_are_summed_per_task_model_and_role_and_harness_steps_are_not_calls()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var store = new AgentRunStore(ui.Workspace, "demo");
        var at = DateTimeOffset.UtcNow;
        var a = store.Start("7", AgentRunRoles.Implementer, 1, 1, "pool-a", at);
        store.Finish(a, at.AddMinutes(1), true, new TokenUsage(100, 50, 0, 0), 0.40m, "opus", null);
        var b = store.Start("7", AgentRunRoles.Reviewer, 1, 1, "pool-a", at.AddMinutes(2));
        store.Finish(b, at.AddMinutes(3), true, new TokenUsage(10, 5, 0, 0), 0.10m, "sonnet", null);
        var gate = store.Start("7", AgentRunRoles.Gate, null, 1, "pool-a", at.AddMinutes(4));
        store.Finish(gate, at.AddMinutes(5), true, TokenUsage.Zero, 0m, null, null);

        var (status, view) = await ui.GetAsync(Url);

        Assert.Equal(HttpStatusCode.OK, status);
        var total = view.GetProperty("total");
        Assert.Equal(2, total.GetProperty("calls").GetInt32());
        Assert.Equal(165, total.GetProperty("tokens").GetInt64());
        Assert.Equal(0.50m, total.GetProperty("costUsd").GetDecimal());
        var task = Assert.Single(view.GetProperty("tasks").EnumerateArray());
        Assert.Equal("7", task.GetProperty("key").GetString());
        Assert.Equal(2, task.GetProperty("calls").GetInt32());
        Assert.Equal(["opus", "sonnet"], view.GetProperty("models").EnumerateArray().Select(m => m.GetProperty("key").GetString()!));
        Assert.Equal("pool-a", Assert.Single(view.GetProperty("poolRuns").EnumerateArray()).GetProperty("key").GetString());
    }
}
