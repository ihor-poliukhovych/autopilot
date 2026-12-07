using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Task 704: a task put back into the pool while a run works gets a free slot before the long task ends.</summary>
public sealed class PoolPutBackWhileRunningTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;

    public PoolPutBackWhileRunningTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private Task<PoolRunResult> RunAsync(Func<string, Task<ImplementResult>> implement, int concurrency = 4) =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false, () => 1, TimeProvider.System), "demo", (id, _) => implement(id),
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Concurrency = concurrency },
                PollInterval = TimeSpan.FromMilliseconds(20),
                HeartbeatInterval = TimeSpan.FromMilliseconds(20),
                State = _state,
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

    private static ImplementResult Published(string id) => new(id, ImplementOutcome.Published, "ok", "autopilot/" + id);

    // pause-allowed: hang guard, ends as soon as the task does
    private static async Task<bool> Within(Task task) => await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(20))) == task;

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!condition() && DateTime.UtcNow < until)
        {
            await Task.Delay(10); // pause-allowed: between two looks at the condition
        }
    }

    /// <summary>Runs "1" long and "2" once; then puts "2" back with <paramref name="putBack"/> and checks it starts again before "1" ends.</summary>
    private async Task<(bool StartedAgain, int Starts)> PutBackAsync(Action putBack)
    {
        _pool.Add("1");
        _pool.Add("2");
        var releaseLong = new TaskCompletionSource();
        var secondDone = new TaskCompletionSource();
        var secondAgain = new TaskCompletionSource();
        var starts = 0;
        var run = RunAsync(async id =>
        {
            if (id == "1")
            {
                await releaseLong.Task;
                return Published(id);
            }

            if (Interlocked.Increment(ref starts) == 1)
            {
                secondDone.TrySetResult();
            }
            else
            {
                secondAgain.TrySetResult();
            }

            return Published(id);
        });

        Assert.True(await Within(secondDone.Task));
        // The run takes "2" out of the pool when it is done; a person puts it back after that.
        await WaitUntilAsync(() => _pool.List().All(e => e.WorkItemId != "2"));
        putBack();
        var again = await Within(secondAgain.Task);
        releaseLong.TrySetResult();
        await run;
        return (again, starts);
    }

    [Fact]
    public async Task A_task_parked_earlier_in_the_run_and_unparked_gets_a_slot_before_the_long_task_ends()
    {
        var (again, starts) = await PutBackAsync(() =>
        {
            _state.Park("2", null, "parked for the test", DateTimeOffset.UtcNow, ParkCode.RetriesUsedUp);
            Assert.True(_state.Unpark("2"));
            _pool.Add("2");
        });

        Assert.True(again);
        Assert.Equal(2, starts);
    }

    [Fact]
    public async Task A_task_put_back_by_a_retry_from_the_site_gets_a_slot_before_the_long_task_ends()
    {
        var (again, starts) = await PutBackAsync(() => _pool.Add("2"));

        Assert.True(again);
        Assert.Equal(2, starts);
    }

    [Fact]
    public async Task A_queued_task_held_back_because_all_slots_are_busy_has_a_waiting_row_that_says_why()
    {
        _pool.Add("1");
        var releaseLong = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var run = RunAsync(async id =>
        {
            if (id == "1")
            {
                started.TrySetResult();
                await releaseLong.Task;
            }

            return Published(id);
        }, concurrency: 1);

        Assert.True(await Within(started.Task));
        _pool.Add("2");
        await WaitUntilAsync(() => _state.Slots().Any(s => s.WorkItemId == "2" && s.State == "waiting"));

        var row = Assert.Single(_state.Slots(), s => s.WorkItemId == "2");
        Assert.Equal("waiting", row.State);
        Assert.Contains("busy", row.Detail, StringComparison.Ordinal);
        releaseLong.TrySetResult();
        await run;
    }
}
