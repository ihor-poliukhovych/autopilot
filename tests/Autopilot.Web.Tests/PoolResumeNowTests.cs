using System.Net;
using System.Text.Json;
using Autopilot.Core.Pool;
using Autopilot.Core.Scheduling;

namespace Autopilot.Web.Tests;

/// <summary>
/// "Resume now" by hand (D-121): lifts the pause, removes the scheduled start after a usage limit, and starts a pool
/// run when none is active, so a pool whose run died paused does not stay "Paused" after the click.
/// </summary>
public sealed class PoolResumeNowTests
{
    private const string Resume = "/api/projects/demo/pool/resume";
    private const string StatusUrl = "/api/projects/demo/pool/status";

    private static async Task<UiFixture> WithPoolAsync(bool task = true)
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        if (task)
        {
            await ui.PostAsync("/api/projects/demo/tasks", new { title = "A", body = "Do it." });
            await ui.PostAsync("/api/projects/demo/pool", new { id = "1" });
        }

        return ui;
    }

    /// <summary>A run that hit the usage limit and then died: its events end in an infrastructure pause.</summary>
    private static void DeadRunPausedOnUsageLimit(UiFixture ui)
    {
        var events = new PoolRunEventStore(ui.Workspace, "demo");
        var t = DateTimeOffset.UtcNow.AddMinutes(-30);
        events.Append("dead", PoolRunEvent.Enqueue, t);
        events.Append("dead", PoolRunEvent.Start, t.AddSeconds(1));
        events.Append("dead", PoolRunEvent.PauseInfrastructure, t.AddSeconds(2), null, Autopilot.Core.Evals.UsageLimit.Reason + " Paused 2 hours.");
    }

    [Fact]
    public async Task Resume_now_on_a_dead_paused_run_starts_a_new_run_and_the_status_is_no_longer_paused()
    {
        await using var ui = await WithPoolAsync();
        DeadRunPausedOnUsageLimit(ui);

        var (status, body) = await ui.PostAsync(Resume);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("started").GetBoolean());
        Assert.True(body.GetProperty("pid").GetInt32() > 0);
        Assert.Contains("pool run started", body.GetProperty("message").GetString(), StringComparison.Ordinal);
        var launched = Assert.Single(ui.Launcher.Launched);
        Assert.Contains("pool", launched.Arguments);
        Assert.Contains("run", launched.Arguments);

        var (_, after) = await ui.GetAsync(StatusUrl);
        Assert.DoesNotContain("Paused", after.GetProperty("subStatus").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, after.GetProperty("pause").ValueKind);
    }

    [Fact]
    public async Task Resume_now_lifts_a_usage_limit_pause_before_its_time_and_removes_the_scheduled_start()
    {
        await using var ui = await WithPoolAsync();
        var state = new PoolStateStore(ui.Workspace, "demo");
        state.Pause(Autopilot.Core.Evals.UsageLimit.Reason, DateTimeOffset.UtcNow.AddHours(2), DateTimeOffset.UtcNow);
        var job = ScheduleService.ResumeJobName("demo");
        ui.Scheduler.Jobs[job] = new ScheduledJob(job, "22:10", "autopilot pool run");
        ui.Scheduler.Jobs["other"] = new ScheduledJob("other", "08:00", "something else");
        ScheduleFailureMarkers.Write(ui.Workspace.Root, "demo", ScheduleFailureMarkers.ResumeJob, new ScheduleFailure(DateTimeOffset.UtcNow, "1.0.0", "unreadable"));
        ScheduleFailureMarkers.Write(ui.Workspace.Root, "demo", ScheduleFailureMarkers.PoolJob, new ScheduleFailure(DateTimeOffset.UtcNow, "1.0.0", "other job"));

        var (status, body) = await ui.PostAsync(Resume);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Null(ScheduleFailureMarkers.Read(ui.Workspace.Root, "demo", ScheduleFailureMarkers.ResumeJob));
        Assert.NotNull(ScheduleFailureMarkers.Read(ui.Workspace.Root, "demo", ScheduleFailureMarkers.PoolJob));
        Assert.True(body.GetProperty("resumed").GetBoolean());
        Assert.True(body.GetProperty("scheduleRemoved").GetBoolean());
        Assert.True(body.GetProperty("started").GetBoolean());
        Assert.Null(state.CurrentPause());
        Assert.False(ui.Scheduler.Jobs.ContainsKey(job));
        Assert.True(ui.Scheduler.Jobs.ContainsKey("other"));
        Assert.Single(ui.Launcher.Launched);
    }

    [Fact]
    public async Task Resume_now_while_a_run_is_active_only_lifts_the_pause()
    {
        await using var ui = await WithPoolAsync();
        var state = new PoolStateStore(ui.Workspace, "demo");
        state.PauseByPerson(DateTimeOffset.UtcNow);
        ui.AliveProcesses.Add(777);
        using var held = new ProjectRunLock(ui.Workspace, pid => pid == 777, () => 777).Acquire("demo", "pool run");

        var (status, body) = await ui.PostAsync(Resume);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("resumed").GetBoolean());
        Assert.False(body.GetProperty("started").GetBoolean());
        Assert.Contains("running pool goes on", body.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Null(state.CurrentPause());
        Assert.Empty(ui.Launcher.Launched);
    }

    [Fact]
    public async Task Resume_now_with_an_empty_pool_starts_nothing_but_ends_the_paused_state()
    {
        await using var ui = await WithPoolAsync(task: false);
        DeadRunPausedOnUsageLimit(ui);

        var (status, body) = await ui.PostAsync(Resume);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(body.GetProperty("started").GetBoolean());
        Assert.Contains("pool is empty", body.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Empty(ui.Launcher.Launched);
        var (_, after) = await ui.GetAsync(StatusUrl);
        Assert.Equal("Working", after.GetProperty("subStatus").GetString());
    }
}
