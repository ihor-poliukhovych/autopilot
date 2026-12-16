using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autopilot.Core;
using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using Autopilot.Core.Settings;
using Autopilot.Core.Workspace;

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
    public async Task The_funnel_of_a_project_without_runs_is_empty_with_200_and_weeks_default_to_four_for_a_missing_or_bad_value()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        foreach (var (query, expected) in new[] { ("", 4), ("?weeks=8", 8), ("?weeks=12", 12), ("?weeks=5", 4), ("?weeks=abc", 4), ("?weeks=-8", 4), ("?weeks=0", 4) })
        {
            var (status, view) = await ui.GetAsync(Url + query);

            Assert.Equal(HttpStatusCode.OK, status);
            var funnel = view.GetProperty("funnel");
            Assert.Equal(expected, funnel.GetProperty("weeks").GetArrayLength());
            Assert.False(funnel.GetProperty("hasData").GetBoolean());
            Assert.Equal(0, funnel.GetProperty("reasons").GetArrayLength());
            Assert.Equal(JsonValueKind.Null, funnel.GetProperty("weeks")[0].GetProperty("gatePassShare").ValueKind);
        }
    }

    [Fact]
    public async Task The_funnel_counts_only_the_tasks_of_the_selected_release()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var project = new ProjectRegistry(ui.Workspace).Get("demo")!;
        new ProjectSettingsService(project.RepositoryFolder, ui.Workspace.ProjectFolder("demo")).Save(JsonNode.Parse("""
            { "releases": { "items": [
              { "name": "A", "branch": "release/A", "state": "current" },
              { "name": "B", "branch": "release/B", "state": "upcoming" } ] } }
            """)!.AsObject());
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "In A", labels = new[] { "release:A" } });
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "In B", labels = new[] { "release:B" } });
        var runs = new RunStore(ui.Workspace, "demo");
        foreach (var id in new[] { "1", "2" })
            runs.Record(new ImplementResult(id, ImplementOutcome.Rejected, "Gate said no", "autopilot/" + id, null, new GateDecision(GateOutcome.Rejected, [])), DateTimeOffset.UtcNow);

        var all = (await ui.GetAsync(Url)).Body.GetProperty("funnel");
        var b = (await ui.GetAsync(Url + "?release=B")).Body.GetProperty("funnel");

        Assert.True(all.GetProperty("hasData").GetBoolean());
        Assert.Equal(2, all.GetProperty("weeks")[0].GetProperty("firstRuns").GetProperty("count").GetInt32());
        Assert.Equal(["2"], b.GetProperty("weeks")[0].GetProperty("firstRuns").GetProperty("taskIds").EnumerateArray().Select(x => x.GetString()!));
        Assert.Equal("Gate said no", Assert.Single(b.GetProperty("reasons").EnumerateArray()).GetProperty("reason").GetString());
        Assert.Equal(["2"], b.GetProperty("reasons")[0].GetProperty("taskIds").EnumerateArray().Select(x => x.GetString()!));
    }

    [Fact]
    public async Task Stored_steps_are_summed_per_task_model_and_role_and_harness_steps_are_not_calls()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var store = new AgentRunStore(ui.Workspace, "demo");
        var at = DateTimeOffset.UtcNow;
        var a = store.Start("7", AgentRunRoles.Builder, 1, 1, "pool-a", at);
        store.Finish(a, at.AddMinutes(1), true, new TokenUsage(100, 50, 0, 0), 0.40m, "opus", null);
        var b = store.Start("7", AgentRunRoles.Reviewer, 1, 1, "pool-a", at.AddMinutes(2));
        store.Finish(b, at.AddMinutes(3), true, new TokenUsage(10, 5, 0, 0), 0.10m, "sonnet", null);
        var gate = store.Start("7", AgentRunRoles.Approve, null, 1, "pool-a", at.AddMinutes(4));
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
