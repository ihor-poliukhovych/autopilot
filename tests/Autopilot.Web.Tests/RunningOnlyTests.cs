using Autopilot.Core.Pool;

namespace Autopilot.Web.Tests;

/// <summary>"Running only" on the Pipeline page shows the tasks the pool runs, not only background jobs (D-044).</summary>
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
        state.SetStage("1", PoolStages.Review(1), 2, T0.AddMinutes(4));
        state.SetSlot("2", "waiting", "shares a path with 1", T0);
        state.Beat(LivePid, DateTimeOffset.UtcNow); // a live pool owns the slots (#575)
        ui.AliveProcesses.Add(LivePid);

        var (_, body) = await ui.GetAsync("/api/projects/demo/tasks");

        var running = body.GetProperty("poolRunning");
        var one = running.GetProperty("1");
        Assert.Equal("review round 1", one.GetProperty("stage").GetString());
        Assert.Equal(2, one.GetProperty("attempt").GetInt32());
        Assert.Equal(T0.AddMinutes(4), one.GetProperty("since").GetDateTimeOffset());
        Assert.False(running.TryGetProperty("2", out _));
    }

    private const int LivePid = 4242;

    private static ProjectScope ScopeOf(UiFixture ui) => new ProjectScopes(ui.Options).Get("demo");

    private static async Task<(UiFixture Ui, PoolStateStore State)> TwoRunningSlotsAsync()
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "One", body = "Do it." });
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "Two", body = "Do it." });
        var state = new PoolStateStore(ui.Workspace, "demo");
        var pool = new PoolService(ui.Workspace, "demo"); // #537: an interrupted row of a task outside the pool is dropped
        pool.Add("1");
        pool.Add("2");
        state.SetSlot("1", "running", "slot 1", T0);
        state.SetStage("1", PoolStages.Approve, 1, T0.AddMinutes(4));
        state.SetSlot("2", "running", "slot 2", T0);
        return (ui, state);
    }

    [Fact]
    public async Task Slots_of_a_pool_with_a_stale_heartbeat_are_not_running()
    {
        var (ui, state) = await TwoRunningSlotsAsync();
        await using var _ = ui;
        state.Beat(LivePid, DateTimeOffset.UtcNow - PoolStateStore.DefaultStaleAfter - TimeSpan.FromMinutes(1));
        ui.AliveProcesses.Add(LivePid);

        var scope = ScopeOf(ui);
        Assert.Empty(TaskOperations.PoolRunning(scope));
        var (_, body) = await ui.GetAsync("/api/projects/demo/tasks");
        Assert.Empty(body.GetProperty("poolRunning").EnumerateObject());
    }

    [Fact]
    public async Task Slots_of_a_pool_whose_process_is_gone_are_not_running()
    {
        var (ui, state) = await TwoRunningSlotsAsync();
        await using var _ = ui;
        state.Beat(LivePid, DateTimeOffset.UtcNow); // fresh, but the process is not alive

        Assert.Empty(TaskOperations.PoolRunning(ScopeOf(ui)));
        var (_, body) = await ui.GetAsync("/api/projects/demo/tasks");
        Assert.Empty(body.GetProperty("poolRunning").EnumerateObject());
    }

    [Fact]
    public async Task Slots_with_no_heartbeat_and_no_live_lock_holder_are_not_running()
    {
        var (ui, state) = await TwoRunningSlotsAsync();
        await using var _ = ui;

        Assert.Empty(TaskOperations.PoolRunning(ScopeOf(ui)));
    }

    [Fact]
    public async Task Slots_of_a_live_pool_are_running_with_stage_attempt_and_since()
    {
        var (ui, state) = await TwoRunningSlotsAsync();
        await using var _ = ui;
        state.Beat(LivePid, DateTimeOffset.UtcNow);
        ui.AliveProcesses.Add(LivePid);

        var running = TaskOperations.PoolRunning(ScopeOf(ui));
        Assert.Equal(["1", "2"], running.Keys.Order());
        Assert.Equal("approve", running["1"].Stage);
        Assert.Equal(1, running["1"].Attempt);
        Assert.Equal(T0.AddMinutes(4), running["1"].Since);
        var (_, body) = await ui.GetAsync("/api/projects/demo/tasks");
        Assert.Equal(2, body.GetProperty("poolRunning").EnumerateObject().Count());
    }

    [Fact]
    public async Task A_live_run_lock_holder_without_a_heartbeat_keeps_the_slots_running()
    {
        var (ui, _) = await TwoRunningSlotsAsync();
        await using var __ = ui;
        ui.AliveProcesses.Add(LivePid);
        using var held = new ProjectRunLock(ui.Workspace, ui.AliveProcesses.Contains, () => LivePid).Acquire("demo", "pool run");

        Assert.Equal(2, TaskOperations.PoolRunning(ScopeOf(ui)).Count);
    }

    [Fact]
    public async Task The_Pool_page_counts_no_running_task_for_a_dead_pool_and_says_it_stopped_with_tasks_left_over()
    {
        var (ui, _) = await TwoRunningSlotsAsync();
        await using var __ = ui;
        var pool = new PoolOperations(ui.Options);

        var tasks = await pool.TasksAsync(ScopeOf(ui), null, CancellationToken.None);
        var status = await pool.StatusAsync(ScopeOf(ui), CancellationToken.None);

        Assert.Equal(0, tasks.Counts.Running);
        Assert.DoesNotContain(tasks.Tasks, t => t.Part == "running");
        Assert.DoesNotContain(status.Slots, s => s.State == "running");
        Assert.False(status.PoolAlive);
        Assert.Equal(2, status.LeftOver);
    }

    [Fact]
    public async Task The_Pool_page_counts_the_running_slots_of_a_live_pool()
    {
        var (ui, state) = await TwoRunningSlotsAsync();
        await using var _ = ui;
        state.Beat(LivePid, DateTimeOffset.UtcNow);
        ui.AliveProcesses.Add(LivePid);
        var pool = new PoolOperations(ui.Options);

        var tasks = await pool.TasksAsync(ScopeOf(ui), null, CancellationToken.None);
        var status = await pool.StatusAsync(ScopeOf(ui), CancellationToken.None);

        Assert.Equal(2, tasks.Counts.Running);
        Assert.Equal(2, status.Slots.Count(s => s.State == "running"));
        Assert.True(status.PoolAlive);
        Assert.Equal(0, status.LeftOver);
    }

    [Fact]
    public void Running_only_shows_the_tasks_the_pool_runs_and_the_ones_a_job_runs()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const pm = await import('./pipeline.js');
            const tasks = {
              items: [{ id: 337 }, { id: 340 }, { id: 12 }, { id: 9 }],
              poolRunning: { 337: { stage: 'review round 1', attempt: 1, since: '2026-11-29T09:58:00Z' }, 340: { stage: 'approve', since: '2026-11-29T09:59:00Z' } },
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
        Assert.Equal("review round 1", v.GetProperty("stage").GetString());
        Assert.Equal("implement", v.GetProperty("job").GetString());
    }
}
