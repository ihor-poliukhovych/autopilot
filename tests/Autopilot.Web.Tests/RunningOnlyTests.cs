using Autopilot.Core.Pool;

namespace Autopilot.Web.Tests;

/// <summary>"Running only" on the Pipeline page shows the tasks the pool runs, not only background jobs (D-043).</summary>
public sealed class RunningOnlyTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task The_task_list_names_the_tasks_the_pool_runs_now_with_their_stage()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "One", body = "Do it." });
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "Two", body = "Do it." });
        var state = new PoolStateStore(ui.Workspace, "demo");
        state.SetSlot("1", "running", "slot 1", T0);
        state.SetStage("1", PoolStages.Reviewer(1), 2, T0.AddMinutes(4));
        state.SetSlot("2", "waiting", "shares a path with 1", T0);

        var (_, body) = await ui.GetAsync("/api/projects/demo/tasks");

        var running = body.GetProperty("poolRunning");
        var one = running.GetProperty("1");
        Assert.Equal("reviewer round 1", one.GetProperty("stage").GetString());
        Assert.Equal(2, one.GetProperty("attempt").GetInt32());
        Assert.Equal(T0.AddMinutes(4), one.GetProperty("since").GetDateTimeOffset());
        Assert.False(running.TryGetProperty("2", out _));
    }

    [Fact]
    public void Running_only_shows_the_tasks_the_pool_runs_and_the_ones_a_job_runs()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const pm = await import('./pipeline.js');
            const tasks = {
              items: [{ id: 337 }, { id: 340 }, { id: 12 }, { id: 9 }],
              poolRunning: { 337: { stage: 'reviewer round 1', attempt: 1, since: '2026-11-29T09:58:00Z' }, 340: { stage: 'gate', since: '2026-11-29T09:59:00Z' } },
            };
            const jobs = [{ job: { workItemId: 12, isActive: true, step: 'implement', startedAt: '2026-11-29T09:00:00Z' } }, { job: { workItemId: 9, isActive: false } }];
            const running = pm.runningOf(tasks, jobs);
            const f = { running: true, active: new Set(running.keys()) };
            console.log(JSON.stringify({ ids: [...running.keys()], shown: tasks.items.filter(i => pm.matches(i, {}, f)).map(i => i.id),
              stage: running.get('337').stage, job: running.get('12').stage }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["337", "340", "12"], v.GetProperty("ids").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal([337, 340, 12], v.GetProperty("shown").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal("reviewer round 1", v.GetProperty("stage").GetString());
        Assert.Equal("implement", v.GetProperty("job").GetString());
    }
}
