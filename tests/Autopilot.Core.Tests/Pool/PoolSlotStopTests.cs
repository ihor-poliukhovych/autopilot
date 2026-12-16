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

    /// <summary>A containment backend that records what the pool asks of it, so no real process is needed.</summary>
    private sealed class FakeBackend : Autopilot.Core.Process.IContainmentBackend
    {
        public List<string> Calls { get; } = [];

        public HashSet<long> Alive { get; } = [];

        public void Prepare(System.Diagnostics.ProcessStartInfo info) => Calls.Add("prepare");

        public long? GroupToReturn { get; set; }

        public long? Attach(System.Diagnostics.Process process) => GroupToReturn;

        public void KillAll(IReadOnlyCollection<long> groups) => Calls.Add("killall");

        public bool KillGroup(long group)
        {
            Calls.Add("kill " + group);
            return Alive.Remove(group);
        }

        public void Close() => Calls.Add("close");
    }

    [Fact]
    public async Task A_run_puts_the_triage_the_agent_and_the_gate_in_one_containment_and_ends_it_with_the_run()
    {
        _pool.Add("1");
        var tasks = new FakeTasks();
        tasks.Untriaged.Add("1");
        var seen = new System.Collections.Concurrent.ConcurrentBag<Autopilot.Core.Process.ProcessContainment?>();
        tasks.Retriage = _ =>
        {
            seen.Add(Autopilot.Core.Process.ProcessContainment.Current);
            return new PoolTriage(PoolTriageState.AgentReady, "Clear.");
        };
        var backend = new FakeBackend();

        var result = await new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            (id, _) =>
            {
                seen.Add(Autopilot.Core.Process.ProcessContainment.Current);
                return Task.FromResult(new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id));
            },
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Unattended = true, Concurrency = 1 },
                Tasks = tasks,
                State = _state,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
                ContainmentBackend = backend,
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        Assert.Single(result.Done);
        Assert.True(seen.Count >= 2, "the triage and the agent both ran");
        var containment = Assert.IsType<Autopilot.Core.Process.ProcessContainment>(seen.First());
        Assert.All(seen, c => Assert.Same(containment, c));
        Assert.Equal(["killall", "close"], backend.Calls);
    }

    [Fact]
    public void The_next_start_ends_the_recorded_groups_of_a_dead_run_by_id_and_skips_a_live_run()
    {
        var folder = Path.Combine(_temp, "containment");
        Directory.CreateDirectory(folder);
        File.WriteAllLines(Path.Combine(folder, "run-100.txt"), ["owner 100 5", "4001", "4002"]);
        File.WriteAllLines(Path.Combine(folder, "run-200.txt"), ["owner 200 6", "5001"]);
        var backend = new FakeBackend { Alive = { 4001 } }; // 4002 ended on its own

        var ended = Autopilot.Core.Process.ProcessContainment.SweepDead(folder, backend, (pid, _) => pid == 200);

        Assert.Equal(1, ended);
        Assert.Equal(["kill 4001", "kill 4002"], backend.Calls);
        Assert.False(File.Exists(Path.Combine(folder, "run-100.txt")));
        Assert.True(File.Exists(Path.Combine(folder, "run-200.txt")));
    }

    [Fact]
    public void A_group_is_ended_and_forgotten_when_its_process_has_ended_so_a_reused_id_is_never_killed_later()
    {
        var folder = Path.Combine(_temp, "containment-release");
        var backend = new FakeBackend { GroupToReturn = 4001 };
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var containment = new Autopilot.Core.Process.ProcessContainment(backend, folder);

        var lease = containment.Attach(self);
        backend.GroupToReturn = 4002;
        var running = containment.Attach(self);
        Assert.Equal(["4001", "4002"], File.ReadAllLines(Directory.GetFiles(folder).Single()).Skip(1));

        lease.Dispose();
        lease.Dispose(); // a second release does nothing

        Assert.Equal(["kill 4001"], backend.Calls);
        Assert.Equal(["4002"], File.ReadAllLines(Directory.GetFiles(folder).Single()).Skip(1));

        containment.KillAll();
        Assert.Equal(["kill 4001", "killall"], backend.Calls);
        running.Dispose();
        containment.Dispose();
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
