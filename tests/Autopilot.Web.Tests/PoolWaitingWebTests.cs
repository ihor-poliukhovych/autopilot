using Autopilot.Core.Pool;

namespace Autopilot.Web.Tests;

/// <summary>#523 and #525 on the Pool status API: whom each waiting task waits for, and the estimate.</summary>
public sealed class PoolWaitingWebTests
{
    private const string StatusUrl = "/api/projects/demo/pool/status";
    private const string Inbox = "/api/projects/demo/inbox";

    private static async Task<UiFixture> WithTasksAsync(int count)
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        for (var i = 1; i <= count; i++)
        {
            await ui.PostAsync("/api/projects/demo/tasks", new { title = "Task " + i, body = "Do it." });
        }

        return ui;
    }

    [Fact]
    public async Task The_status_counts_each_waiting_task_in_one_group_and_says_what_it_waits_for()
    {
        await using var ui = await WithTasksAsync(5);
        var state = new PoolStateStore(ui.Workspace, "demo");
        var now = DateTimeOffset.UtcNow;
        state.Park("1", "secrets", "Triage says the question is about secrets, which is always left to a person.", now);
        state.Park("2", null, "It depends on a task that did not finish (task 1 was not completed).", now);
        state.Park("3", null, "The master already made 100 decisions in this run.", now);
        var pool = new PoolService(ui.Workspace, "demo");
        pool.Add("4");
        pool.Add("5");
        // A live run's slots are covered in Core (PoolWaitingTests); without a live run the status releases them.

        var (_, body) = await ui.GetAsync(StatusUrl);

        var counts = body.GetProperty("waitCounts");
        Assert.Equal(1, counts.GetProperty("you").GetInt32());
        Assert.Equal(1, counts.GetProperty("otherTask").GetInt32());
        Assert.Equal(2, counts.GetProperty("slot").GetInt32());
        Assert.Equal(1, counts.GetProperty("pool").GetInt32());
        var waiting = body.GetProperty("waiting").EnumerateArray().ToDictionary(w => w.GetProperty("id").GetString()!);
        Assert.Equal("you", waiting["1"].GetProperty("group").GetString());
        Assert.Equal("owner-only", waiting["1"].GetProperty("code").GetString());
        Assert.Equal("parked: secrets", waiting["1"].GetProperty("text").GetString());
        Assert.Equal("otherTask", waiting["2"].GetProperty("group").GetString());
        Assert.Equal("1", waiting["2"].GetProperty("waitsFor").GetString());
        Assert.Equal("pool", waiting["3"].GetProperty("group").GetString());
        Assert.Equal("slot", waiting["4"].GetProperty("group").GetString());
        Assert.Equal("not-triaged", waiting["4"].GetProperty("code").GetString());
    }

    [Fact]
    public async Task The_status_carries_percent_done_and_the_estimate_state()
    {
        await using var ui = await WithTasksAsync(3);
        var events = new PoolRunEventStore(ui.Workspace, "demo");
        var t = DateTimeOffset.UtcNow.AddMinutes(-30);
        events.Append("r", PoolRunEvent.Enqueue, t);
        events.Append("r", PoolRunEvent.Start, t);
        events.Append("r", PoolRunEvent.TaskMerged, t.AddMinutes(5), "1", "merged");
        new PoolService(ui.Workspace, "demo").Add("2");
        new PoolService(ui.Workspace, "demo").Add("3");

        var (_, body) = await ui.GetAsync(StatusUrl);

        var estimate = body.GetProperty("estimate");
        Assert.Equal(33, estimate.GetProperty("percent").GetInt32());
        Assert.Equal("not-enough-data", estimate.GetProperty("state").GetString());
        Assert.Equal(2, estimate.GetProperty("left").GetInt32());
        Assert.True(estimate.TryGetProperty("budget", out var budget));
        Assert.True(budget.TryGetProperty("used", out _));
    }

    [Fact]
    public async Task The_inbox_lists_only_parked_tasks_that_wait_for_a_person()
    {
        await using var ui = await WithTasksAsync(3);
        var state = new PoolStateStore(ui.Workspace, "demo");
        var now = DateTimeOffset.UtcNow;
        state.Park("1", "paid", "It costs money.", now);
        state.Park("2", null, "It depends on a task that did not finish (task 1 was not completed).", now);
        state.Park("3", null, "The master already made 100 decisions in this run.", now);

        var (_, items) = await ui.GetAsync(Inbox);

        Assert.Equal(["1"], items.EnumerateArray().Select(e => e.GetProperty("id").GetString()));
    }
}
