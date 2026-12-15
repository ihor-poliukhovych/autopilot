using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>A running pool reads its queue from the store each cycle, so add, move and remove take effect at once.</summary>
public sealed class PoolRereadTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;

    public PoolRereadTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private Task<PoolRunResult> RunAsync(Func<string, Task<ImplementResult>> implement) =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false, () => 1, TimeProvider.System), "demo", (id, _) => implement(id),
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Concurrency = 1 },
                PollInterval = TimeSpan.FromMilliseconds(20),
                HeartbeatInterval = TimeSpan.FromMilliseconds(20),
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

    private static ImplementResult Published(string id) => new(id, ImplementOutcome.Published, "ok", "autopilot/" + id);

    [Fact]
    public async Task A_task_added_while_the_pool_runs_is_started_in_the_same_run()
    {
        _pool.Add("1");
        var started = new List<string>();
        var release = new TaskCompletionSource();
        var result = await RunAsync(async id =>
        {
            lock (started) { started.Add(id); }
            if (id == "1")
            {
                _pool.Add("2");
                await Task.Yield();
            }

            return Published(id);
        });

        Assert.Equal(["1", "2"], started);
        Assert.Equal(["1", "2"], result.Done.Select(d => d.WorkItemId));
        Assert.Empty(result.NotReached);
        release.TrySetResult();
    }

    [Fact]
    public async Task A_task_this_run_finished_and_a_person_put_back_runs_again_in_the_same_run()
    {
        _pool.Add("1");
        _pool.Add("2");
        var started = new List<string>();
        var result = await RunAsync(async id =>
        {
            int runsOfOne;
            lock (started) { started.Add(id); runsOfOne = started.Count(s => s == "1"); }
            if (id == "2")
            {
                // What "pool unpark 1" does while the pool runs: task 1 is back at the end of the queue.
                _pool.Add("1");
                await Task.Yield();
            }

            return id == "1" && runsOfOne == 1 ? new ImplementResult(id, ImplementOutcome.Rejected, "gate", null) : Published(id);
        });

        Assert.Equal(["1", "2", "1"], started);
        Assert.Contains(result.Done, d => d.WorkItemId == "1");
    }

    [Fact]
    public async Task A_waiting_task_moved_with_Move_changes_which_task_is_picked_next()
    {
        _pool.Add("1");
        _pool.Add("2");
        _pool.Add("3");
        var started = new List<string>();
        await RunAsync(async id =>
        {
            lock (started) { started.Add(id); }
            if (id == "1")
            {
                _pool.Move("3", 1);
                await Task.Yield();
            }

            return Published(id);
        });

        Assert.Equal(["1", "3", "2"], started);
    }

    [Fact]
    public async Task A_waiting_task_removed_with_Remove_is_never_started_and_is_not_listed_as_not_reached()
    {
        _pool.Add("1");
        _pool.Add("2");
        var started = new List<string>();
        var result = await RunAsync(async id =>
        {
            lock (started) { started.Add(id); }
            _pool.Remove("2");
            await Task.Yield();
            return Published(id);
        });

        Assert.Equal(["1"], started);
        Assert.Equal(["1"], result.Done.Select(d => d.WorkItemId));
        Assert.Empty(result.NotReached);
    }

    [Fact]
    public async Task A_closed_task_in_the_queue_is_dropped_with_a_pool_event_and_never_started()
    {
        _pool.Add("1");
        _pool.Add("2");
        var tasks = new FakeTasks();
        tasks.Gone.Add("2");
        var events = new PoolRunEventStore(_workspace, "demo");
        var started = new List<string>();
        var result = await new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false, () => 1, TimeProvider.System), "demo",
            (id, _) => { lock (started) { started.Add(id); } return Task.FromResult(Published(id)); },
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Concurrency = 1 },
                PollInterval = TimeSpan.FromMilliseconds(20),
                HeartbeatInterval = TimeSpan.FromMilliseconds(20),
                Tasks = tasks,
                Events = events,
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        Assert.Equal(["1"], started);
        Assert.Equal(["1"], result.Done.Select(d => d.WorkItemId));
        Assert.Contains(events.OfKind(PoolRunEvent.TaskDropped), e => e.TaskId == "2");
    }

    [Fact]
    public async Task A_task_labelled_person_in_the_queue_is_dropped_and_never_triaged_or_implemented()
    {
        _pool.Add("1");
        _pool.Add("2");
        var tasks = new FakeTasks();
        tasks.Person.Add("2");
        var events = new PoolRunEventStore(_workspace, "demo");
        var started = new List<string>();
        var result = await new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false, () => 1, TimeProvider.System), "demo",
            (id, _) => { lock (started) { started.Add(id); } return Task.FromResult(Published(id)); },
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Concurrency = 1 },
                PollInterval = TimeSpan.FromMilliseconds(20),
                HeartbeatInterval = TimeSpan.FromMilliseconds(20),
                Tasks = tasks,
                Events = events,
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        Assert.Equal(["1"], started);
        Assert.DoesNotContain("2", tasks.Triaged);
        Assert.Equal(["1"], result.Done.Select(d => d.WorkItemId));
        Assert.DoesNotContain(_pool.List(), e => e.WorkItemId == "2");
        Assert.Contains(events.OfKind(PoolRunEvent.TaskDropped), e => e.TaskId == "2" && e.Detail == PersonTasks.DroppedDetail);
    }

    private async Task<(PoolRunResult Result, List<string> Started, bool Finished)> RunGoneWhileRunningAsync(FakeTasks tasks, Action<string> change)
    {
        var started = new List<string>();
        var finishedFirst = false;
        var result = await new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false, () => 1, TimeProvider.System), "demo",
            async (id, token) =>
            {
                lock (started) { started.Add(id); }
                if (id == "1")
                {
                    change(id);
                    // A long step: only the stop of the run ends it before the next step.
                    await Task.Delay(TimeSpan.FromSeconds(30), token); // pause-allowed: the run is stopped by its token, never waited out
                    finishedFirst = true;
                }

                return Published(id);
            },
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Concurrency = 1 },
                PollInterval = TimeSpan.FromMilliseconds(20),
                HeartbeatInterval = TimeSpan.FromMilliseconds(20),
                Tasks = tasks,
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        return (result, started, finishedFirst);
    }

    [Fact]
    public async Task A_running_task_removed_from_the_pool_ends_its_run_and_frees_the_slot()
    {
        _pool.Add("1");
        _pool.Add("2");
        var (result, started, finishedFirst) = await RunGoneWhileRunningAsync(new FakeTasks(), id => _pool.Remove(id));

        Assert.False(finishedFirst);
        Assert.Equal(["1", "2"], started);
        Assert.Equal(["2"], result.Done.Select(d => d.WorkItemId));
        Assert.Contains(result.NotReached, n => n.Contains("removed from the pool while running"));
    }

    [Fact]
    public async Task A_running_task_closed_while_it_runs_ends_its_run_and_is_not_published()
    {
        _pool.Add("1");
        _pool.Add("2");
        var tasks = new FakeTasks();
        var (result, started, finishedFirst) = await RunGoneWhileRunningAsync(tasks, id => tasks.Gone.Add(id));

        Assert.False(finishedFirst);
        Assert.Equal(["1", "2"], started);
        Assert.Equal(["2"], result.Done.Select(d => d.WorkItemId));
        Assert.Contains(result.NotReached, n => n.Contains("closed while running"));
    }
}
