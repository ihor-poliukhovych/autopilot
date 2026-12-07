using System.Net;
using Autopilot.Core.Evals;
using Autopilot.Core.Pool;
using Autopilot.Core.Scheduling;

namespace Autopilot.Web.Tests;

public sealed class PoolPauseNowApiTests
{
    [Fact]
    public async Task Pause_without_a_body_lets_tasks_finish_and_pause_now_stops_them()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync("demo");

        var (soft, softBody) = await ui.PostAsync("/api/projects/demo/pool/pause");
        Assert.Equal(HttpStatusCode.OK, soft);
        Assert.False(softBody.GetProperty("pause").GetProperty("stopsRunning").GetBoolean());

        var (hard, hardBody) = await ui.PostAsync("/api/projects/demo/pool/pause", new { now = true });
        Assert.Equal(HttpStatusCode.OK, hard);
        Assert.True(hardBody.GetProperty("pause").GetProperty("stopsRunning").GetBoolean());
    }

    [Fact]
    public async Task The_inbox_promises_a_start_only_when_one_is_scheduled()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync("demo");
        new PoolStateStore(ui.Workspace, "demo").Pause(UsageLimit.Reason, DateTimeOffset.UtcNow.AddHours(2), DateTimeOffset.UtcNow);

        var (_, before) = await ui.GetAsync("/api/projects/demo/inbox");
        Assert.False(before[0].GetProperty("pause").GetProperty("restartScheduled").GetBoolean());

        var job = ScheduleService.ResumeJobName("demo");
        ui.Scheduler.Jobs[job] = new ScheduledJob(job, "19:01", "autopilot pool run --resume-limit");

        var (_, after) = await ui.GetAsync("/api/projects/demo/inbox");
        Assert.True(after[0].GetProperty("pause").GetProperty("restartScheduled").GetBoolean());
    }

    [Fact]
    public async Task The_pool_page_offers_pause_now()
    {
        await using var ui = new UiFixture();

        var js = await ui.Client.GetStringAsync("/js/pool.js");

        Assert.Contains("confirm: 'Pause now', danger: true", js, StringComparison.Ordinal);
        Assert.Contains("{ now: true }", js, StringComparison.Ordinal);
    }
}
