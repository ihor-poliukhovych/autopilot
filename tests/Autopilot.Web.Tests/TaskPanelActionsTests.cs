using System.Net;
using Autopilot.Core.Pool;

namespace Autopilot.Web.Tests;

/// <summary>Task 852: the two actions of the task panel's next-step bar the server did not have.</summary>
public sealed class TaskPanelActionsTests
{
    private const string Base = "/api/projects/demo";

    private static async Task<UiFixture> WithProjectAsync()
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        return ui;
    }

    private static async Task<int> AddTaskAsync(UiFixture ui)
    {
        var (status, body) = await ui.PostAsync($"{Base}/tasks", new { title = "Show the release date" });
        Assert.True(status is HttpStatusCode.OK or HttpStatusCode.Created, body.ToString());
        return body.GetProperty("number").GetInt32();
    }

    private static string[] Labels(System.Text.Json.JsonElement body) =>
        [.. body.GetProperty("labels").EnumerateArray().Select(l => l.GetString()!)];

    [Fact]
    public async Task Stop_asks_the_live_pool_run_to_stop_that_slot_only()
    {
        await using var ui = await WithProjectAsync();
        var state = new PoolStateStore(ui.Workspace, "demo");
        state.Beat(Environment.ProcessId, DateTimeOffset.UtcNow); // a live run owns the slots
        state.SetSlot("1", "running", "slot 1", DateTimeOffset.UtcNow);
        state.SetSlot("2", "running", "slot 2", DateTimeOffset.UtcNow);

        var (status, body) = await ui.PostAsync($"{Base}/pool/slots/1/stop");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("stopped").GetBoolean());
        Assert.Equal(["1"], state.TakeSlotStops());
    }

    [Fact]
    public async Task Stop_is_false_for_a_task_that_does_not_run_in_a_slot()
    {
        await using var ui = await WithProjectAsync();
        var state = new PoolStateStore(ui.Workspace, "demo");
        state.Beat(Environment.ProcessId, DateTimeOffset.UtcNow);
        state.SetSlot("2", "waiting", "all 1 slot(s) are busy", DateTimeOffset.UtcNow);

        var (_, missing) = await ui.PostAsync($"{Base}/pool/slots/1/stop");
        var (_, waiting) = await ui.PostAsync($"{Base}/pool/slots/2/stop");

        Assert.False(missing.GetProperty("stopped").GetBoolean());
        Assert.False(waiting.GetProperty("stopped").GetBoolean());
        Assert.Empty(state.TakeSlotStops());
    }

    [Fact]
    public async Task Stop_is_false_for_a_slot_left_over_by_a_pool_that_died()
    {
        await using var ui = await WithProjectAsync();
        var state = new PoolStateStore(ui.Workspace, "demo");
        state.SetSlot("1", "running", "slot 1", DateTimeOffset.UtcNow); // no run beats

        var (_, body) = await ui.PostAsync($"{Base}/pool/slots/1/stop");

        Assert.False(body.GetProperty("stopped").GetBoolean());
        Assert.Empty(state.TakeSlotStops());
    }

    [Fact]
    public async Task Verify_dev_adds_verified_dev_to_a_merged_task()
    {
        await using var ui = await WithProjectAsync();
        var number = await AddTaskAsync(ui);
        await ui.PostAsync($"{Base}/tasks/{number}/close");

        var (status, body) = await ui.PostAsync($"{Base}/tasks/{number}/verify", new { stage = "dev" });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("verified:dev", Labels(body));
        Assert.DoesNotContain("verified:prod", Labels(body));
    }

    [Fact]
    public async Task Verify_dev_takes_an_open_task_a_person_merged()
    {
        await using var ui = await WithProjectAsync();
        var number = await AddTaskAsync(ui);
        var runs = new Autopilot.Core.Runs.RunStore(ui.Workspace, "demo");
        var run = runs.Record(new Autopilot.Core.Pipeline.ImplementResult(number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Autopilot.Core.Pipeline.ImplementOutcome.Published, "ok", $"autopilot/{number}"), DateTimeOffset.UtcNow);
        Assert.True(runs.RecordDecision(run.Id, Autopilot.Core.Runs.HumanDecision.Merged));

        var (status, body) = await ui.PostAsync($"{Base}/tasks/{number}/verify", new { stage = "dev" });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("verified:dev", Labels(body));
    }

    [Fact]
    public async Task Verify_prod_adds_verified_prod_and_verified_dev()
    {
        await using var ui = await WithProjectAsync();
        var number = await AddTaskAsync(ui);
        await ui.PostAsync($"{Base}/tasks/{number}/close");

        var (status, body) = await ui.PostAsync($"{Base}/tasks/{number}/verify", new { stage = "prod" });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("verified:dev", Labels(body));
        Assert.Contains("verified:prod", Labels(body));

        // Asking again changes nothing: each label is there once.
        var (_, again) = await ui.PostAsync($"{Base}/tasks/{number}/verify", new { stage = "prod" });
        Assert.Equal(Labels(body), Labels(again));
    }

    [Fact]
    public async Task Verify_refuses_a_task_that_is_not_merged()
    {
        await using var ui = await WithProjectAsync();
        var number = await AddTaskAsync(ui);

        var (status, body) = await ui.PostAsync($"{Base}/tasks/{number}/verify", new { stage = "dev" });

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("not merged", body.GetProperty("error").GetString(), StringComparison.Ordinal);
        var (_, task) = await ui.GetAsync($"{Base}/tasks/{number}");
        Assert.DoesNotContain("verified:dev", task.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Verify_refuses_an_unknown_stage_and_an_unknown_task()
    {
        await using var ui = await WithProjectAsync();
        var number = await AddTaskAsync(ui);
        await ui.PostAsync($"{Base}/tasks/{number}/close");

        var (badStage, _) = await ui.PostAsync($"{Base}/tasks/{number}/verify", new { stage = "staging" });
        var (unknown, _) = await ui.PostAsync($"{Base}/tasks/999/verify", new { stage = "dev" });

        Assert.Equal(HttpStatusCode.BadRequest, badStage);
        Assert.Equal(HttpStatusCode.NotFound, unknown);
    }

    [Fact]
    public async Task Verify_refuses_a_tracker_project()
    {
        await using var ui = new UiFixture();
        var (created, project) = await ui.PostAsync("/api/projects", ui.Draft("demo", "azure-devops"));
        Assert.True(created == HttpStatusCode.Created, project.ToString());

        var (status, body) = await ui.PostAsync($"{Base}/tasks/1/verify", new { stage = "dev" });

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("live in its tracker", body.GetProperty("error").GetString(), StringComparison.Ordinal);
    }
}
