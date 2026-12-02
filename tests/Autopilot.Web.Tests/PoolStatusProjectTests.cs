using Autopilot.Core.Pool;

namespace Autopilot.Web.Tests;

public sealed class PoolStatusProjectTests
{
    [Fact]
    public async Task The_status_of_a_project_with_no_runs_has_no_events_and_zero_counters()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync("alpha");
        await ui.CreateProjectAsync("beta");
        var t = DateTimeOffset.UtcNow.AddMinutes(-10);
        var alpha = new PoolRunEventStore(ui.Workspace, "alpha");
        alpha.Append("run-a", PoolRunEvent.Start, t);
        alpha.Append("run-a", PoolRunEvent.TaskMerged, t.AddMinutes(1), "1", "merged");

        var (_, a) = await ui.GetAsync("/api/projects/alpha/pool/status");
        var (_, b) = await ui.GetAsync("/api/projects/beta/pool/status");

        Assert.Equal(1, a.GetProperty("progress").GetProperty("done").GetInt32());
        Assert.Equal(2, a.GetProperty("timeline").GetArrayLength());
        Assert.Equal("Planned", b.GetProperty("status").GetString());
        Assert.Equal(0, b.GetProperty("progress").GetProperty("done").GetInt32());
        Assert.Equal(0, b.GetProperty("progress").GetProperty("total").GetInt32());
        Assert.Empty(b.GetProperty("timeline").EnumerateArray());
        Assert.Empty(b.GetProperty("queue").EnumerateArray());
        Assert.Empty(b.GetProperty("mergedTaskIds").EnumerateArray());
    }

    [Fact]
    public async Task The_task_list_of_a_project_with_no_runs_is_empty()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync("alpha");
        await ui.CreateProjectAsync("beta");
        new PoolRunEventStore(ui.Workspace, "alpha").Append("run-a", PoolRunEvent.TaskMerged, DateTimeOffset.UtcNow, "1", "merged");

        var (_, b) = await ui.GetAsync("/api/projects/beta/pool/tasks?scope=all");

        Assert.Empty(b.GetProperty("tasks").EnumerateArray());
        Assert.Equal(0, b.GetProperty("counts").GetProperty("done").GetInt32());
    }
}
