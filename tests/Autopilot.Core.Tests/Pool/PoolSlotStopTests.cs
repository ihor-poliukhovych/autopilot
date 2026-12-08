using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Workspace;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Task 852: a person stops one task in its pool slot; the task is parked as interrupted, the other slots go on.</summary>
public sealed class PoolSlotStopTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero));

    public PoolSlotStopTests()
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

    private Task<PoolRunResult> Run(Func<string, CancellationToken, Task<ImplementResult>> implement) =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo", implement,
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Unattended = true, Concurrency = 2 },
                Tasks = new FakeTasks(),
                State = _state,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

    [Fact]
    public async Task Stopping_one_slot_parks_that_task_as_interrupted_and_the_other_slot_goes_on()
    {
        _pool.Add("1");
        _pool.Add("2");
        var started = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
        var stopped = new System.Collections.Concurrent.ConcurrentBag<string>();
        var finishTwo = new TaskCompletionSource();
        async Task<ImplementResult> Implement(string id, CancellationToken ct)
        {
            started[id] = true;
            try
            {
                if (id == "2")
                {
                    await finishTwo.Task.WaitAsync(ct);
                    return new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id);
                }

                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                stopped.Add(id);
                throw;
            }

            return new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id);
        }

        var run = Run(Implement);
        await Wait.UntilAsync(() => started.Count == 2 || run.IsCompleted, "both agents to start");

        Assert.True(_state.RequestSlotStop("1", _clock.GetUtcNow()));
        await Wait.UntilAsync(() => stopped.Contains("1") || run.IsCompleted, "the stopped agent to end");

        // The other slot still runs: its agent was not stopped and its slot is kept.
        Assert.DoesNotContain("2", stopped);
        Assert.Contains(_state.Slots(), s => s.WorkItemId == "2" && s.State == "running");

        finishTwo.SetResult();
        var result = await Wait.ForAsync(run, "the pool run to end");

        Assert.DoesNotContain("2", stopped);
        var parked = Assert.Single(_state.Parked());
        Assert.Equal("1", parked.WorkItemId);
        Assert.Equal(PoolStateStore.PersonSlotStopReason, parked.Reason);
        Assert.Equal(nameof(ParkCode.Interrupted), parked.Code);
        Assert.Equal("1", Assert.Single(result.Parked).WorkItemId);
        Assert.Null(result.StoppedBecause);
        Assert.DoesNotContain(_pool.List(), e => e.WorkItemId == "1");
        Assert.Empty(_state.TakeSlotStops());
    }

    [Fact]
    public void A_stop_is_asked_only_for_a_task_that_runs_in_a_slot()
    {
        Assert.False(_state.RequestSlotStop("1", _clock.GetUtcNow()));
        _state.SetSlot("1", "waiting", "all 1 slot(s) are busy", _clock.GetUtcNow());
        Assert.False(_state.RequestSlotStop("1", _clock.GetUtcNow()));
        Assert.Empty(_state.TakeSlotStops());

        _state.SetSlot("1", "running", "slot 1", _clock.GetUtcNow());
        Assert.True(_state.RequestSlotStop("1", _clock.GetUtcNow()));
        Assert.Equal(["1"], _state.TakeSlotStops());
        Assert.Empty(_state.TakeSlotStops());
    }

    [Fact]
    public void A_stop_request_is_forgotten_when_the_task_starts_again()
    {
        _state.SetSlot("1", "running", "slot 1", _clock.GetUtcNow());
        Assert.True(_state.RequestSlotStop("1", _clock.GetUtcNow()));

        _state.ClearSlotStop("1");

        Assert.Empty(_state.TakeSlotStops());
    }
}
