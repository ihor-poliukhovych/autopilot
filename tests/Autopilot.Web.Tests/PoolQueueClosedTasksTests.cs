using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>Task 655: the queue never shows a closed task, and never a row without its title.</summary>
public sealed class PoolQueueClosedTasksTests
{
    private static async Task<(UiFixture Ui, LocalTaskService Tasks, PoolService Pool)> SetupAsync()
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync("alpha");
        return (ui, new LocalTaskService(ui.Workspace, "alpha"), new PoolService(ui.Workspace, "alpha"));
    }

    [Fact]
    public async Task A_closed_task_already_in_the_queue_is_dropped_by_the_next_read_with_a_pool_event()
    {
        var (ui, tasks, pool) = await SetupAsync();
        await using var _ = ui;
        var open = tasks.Add("Open task");
        var closed = tasks.Add("Closed task");
        pool.Add(open.Id);
        pool.Add(closed.Id);
        tasks.Close(closed.Number);
        pool.Add(closed.Id); // as an older build left it: closed, but still queued
        new PoolRunEventStore(ui.Workspace, "alpha").Append("run-a", PoolRunEvent.Start, DateTimeOffset.UtcNow);

        var (_, view) = await ui.GetAsync("/api/projects/alpha/pool/tasks");

        var queue = view.GetProperty("tasks").EnumerateArray().Where(t => t.GetProperty("part").GetString() == "queue").ToList();
        Assert.Equal([open.Id], queue.Select(t => t.GetProperty("id").GetString()));
        Assert.Equal("Open task", queue[0].GetProperty("title").GetString());
        Assert.Equal([open.Id], pool.List().Select(e => e.WorkItemId));
        Assert.Contains(new PoolRunEventStore(ui.Workspace, "alpha").OfKind(PoolRunEvent.TaskDropped), e => e.TaskId == closed.Id);
    }

    [Fact]
    public async Task A_missing_task_in_the_queue_says_it_was_not_found()
    {
        var (ui, _, pool) = await SetupAsync();
        await using var _ = ui;
        pool.Add("404");

        var (_, status) = await ui.GetAsync("/api/projects/alpha/pool/status");

        var row = Assert.Single(status.GetProperty("queue").EnumerateArray());
        Assert.Equal("Task #404 not found", row.GetProperty("title").GetString());
    }
}
