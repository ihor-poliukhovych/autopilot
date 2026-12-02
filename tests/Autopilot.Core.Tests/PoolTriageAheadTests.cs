using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Queued tasks are triaged in the background while the pool works (task 322).</summary>
public sealed class PoolTriageAheadTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 11, 28, 1, 0, 0, TimeSpan.Zero));
    private readonly IdleTurns _idle = new();
    private readonly FakeTasks _tasks = new();
    private PoolConfig _config = new() { Unattended = true, Concurrency = 1 };

    public PoolTriageAheadTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _tasks.Retriage = id => new PoolTriage(PoolTriageState.AgentReady, "Clear.");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private static ImplementResult Done(string id) => new(id, ImplementOutcome.Published, "ok", "autopilot/" + id);

    private Task<PoolRunResult> RunAsync(Func<string, Task<ImplementResult>> implement, TaskRunLock? locks = null) =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo", (id, _) => implement(id),
            new PoolRunOptions
            {
                Config = () => _config,
                Master = new FakeMaster(),
                Tasks = _tasks,
                State = new PoolStateStore(_workspace, "demo"),
                TaskLock = locks ?? new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                IsProcessAlive = locks is null ? null : _ => true,
                PollInterval = TimeSpan.FromMilliseconds(20),
                TriageAheadIdle = _idle.Turn,
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None).NotCrashedAsync();

    private int Triages(string id)
    {
        lock (_tasks.Triaged) { return _tasks.Triaged.Count(t => t == id); }
    }

    // Task 1 runs (and waits for the gate) while tasks 2 to 4 are untriaged: returns the most triages that ran at once.
    private async Task<int> MostAtOnceAsync(int triageConcurrency)
    {
        _config = _config with { Triage = new PoolTriageConfig { Concurrency = triageConcurrency } };
        _pool.Add("1");
        _pool.Add("2");
        _pool.Add("3");
        _pool.Add("4");
        _tasks.Untriaged.UnionWith(["2", "3", "4"]);
        int active = 0, most = 0;
        var together = new Meeting(triageConcurrency);
        _tasks.RetriageHook = async _ =>
        {
            var now = Interlocked.Increment(ref active);
            int seen;
            while ((seen = Volatile.Read(ref most)) < now && Interlocked.CompareExchange(ref most, now, seen) != seen)
            {
            }

            if (triageConcurrency > 1)
            {
                // Hold each triage until as many run at once as the setting allows, so a slow machine that starts
                // the next one late does not end the first before the others begin.
                await Wait.ForAsync(together.ArriveAsync(), "the triages to run at the same time");
            }
            else
            {
                // Keep the triage open until the background step has looked again with it running: a second triage
                // that the step wrongly started would be counted by then.
                await _idle.NextAsync((_, running) => running > 0, "the background step to look while a triage runs");
            }

            Interlocked.Decrement(ref active);
        };

        var gate = new TaskCompletionSource();
        var run = RunAsync(async id =>
        {
            if (id == "1")
            {
                await gate.Task;
            }

            return Done(id);
        });

        await Wait.UntilAsync(() => Triages("2") + Triages("3") + Triages("4") == 3, "tasks 2 to 4 to be triaged");
        gate.SetResult();
        await run;
        return most;
    }

    [Fact]
    public void The_triage_concurrency_defaults_to_3_and_a_value_below_1_is_refused()
    {
        Assert.Equal(3, new AutopilotConfig().Pool.Triage.Concurrency);
        var config = ConfigLoader.Parse("""{ "pool": { "triage": { "concurrency": 2 } } }""");
        Assert.Equal(2, config.Pool.Triage.Concurrency);
        Assert.Empty(ConfigLoader.Validate(config));
        Assert.Contains(ConfigLoader.Validate(config with { Pool = config.Pool with { Triage = new PoolTriageConfig { Concurrency = 0 } } }),
            p => p.Contains("pool.triage.concurrency", StringComparison.Ordinal) && p.Contains('1', StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_triage_concurrency_3_three_untriaged_queued_tasks_are_triaged_at_the_same_time()
    {
        Assert.Equal(3, await MostAtOnceAsync(3));
    }

    [Fact]
    public async Task With_triage_concurrency_1_the_triages_run_one_after_another()
    {
        Assert.Equal(1, await MostAtOnceAsync(1));
    }

    [Fact]
    public async Task A_task_that_waits_for_a_task_still_in_the_pool_is_not_triaged_ahead()
    {
        _pool.Add("1");
        _pool.Add("2");
        _pool.Add("3");
        _tasks.Untriaged.UnionWith(["2", "3"]);
        _tasks.Infos["2"] = new PoolTaskInfo("2", "", ["**"], ["1"]);
        var gate = new TaskCompletionSource();
        var run = RunAsync(async id =>
        {
            if (id == "1")
            {
                await gate.Task;
            }

            return Done(id);
        });

        await Wait.UntilAsync(() => Triages("3") == 1, "task 3 to be triaged");
        await _idle.NextAsync((queued, running) => queued.Contains("2") && running == 0, "the background step to have passed over task 2");
        Assert.Equal(0, Triages("2")); // task 1 still runs: triage now could only ask to wait for it
        gate.SetResult();
        var result = await run;

        Assert.Equal(["1", "2", "3"], result.Done.Select(d => d.WorkItemId).Order());
        Assert.Equal(1, Triages("2"));
    }

    [Fact]
    public async Task Untriaged_queued_tasks_are_triaged_in_the_background_while_another_task_runs_and_not_again_by_their_own_run()
    {
        var result = await TriagedWhileRunningAsync();

        Assert.Equal(["1", "2", "3"], result.Done.Select(d => d.WorkItemId).Order());
        Assert.Equal(1, Triages("2"));
        Assert.Equal(1, Triages("3"));
    }

    private async Task<PoolRunResult> TriagedWhileRunningAsync()
    {
        _pool.Add("1");
        _pool.Add("2");
        _pool.Add("3");
        _tasks.Untriaged.UnionWith(["2", "3"]);
        var gate = new TaskCompletionSource();
        var run = RunAsync(async id =>
        {
            if (id == "1")
            {
                await gate.Task;
            }

            return Done(id);
        });

        await Wait.UntilAsync(() => Triages("2") == 1 && Triages("3") == 1, "tasks 2 and 3 to be triaged");
        gate.SetResult();
        return await run;
    }

    [Fact]
    public async Task A_triage_that_is_running_for_a_task_is_not_started_a_second_time_by_the_tasks_own_run()
    {
        // Task 2 shares files with task 1, so it starts only after task 1; its triage is slow and still runs then.
        _pool.Add("1");
        _pool.Add("2");
        _tasks.Untriaged.Add("2");
        _tasks.Infos["1"] = new PoolTaskInfo("1", "", ["src/**"], []);
        _tasks.Infos["2"] = new PoolTaskInfo("2", "", ["src/**"], []);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = new PoolStateStore(_workspace, "demo");
        _tasks.RetriageHook = async _ =>
        {
            entered.TrySetResult();
            // The triage stays open until task 2 has its slot, so the task's own run begins while it runs.
            await Wait.UntilAsync(() => state.Slots().Any(s => s.WorkItemId == "2" && s.State == "running"), "task 2 to get its slot");
        };

        var result = await RunAsync(async id =>
        {
            if (id == "1")
            {
                await entered.Task;
            }

            return Done(id);
        });

        Assert.Equal(["1", "2"], result.Done.Select(d => d.WorkItemId).Order());
        Assert.Equal(1, Triages("2"));
    }

    [Fact]
    public async Task A_task_whose_triage_another_process_holds_is_not_triaged_in_the_background()
    {
        _pool.Add("1");
        _pool.Add("2");
        _tasks.Untriaged.Add("2");
        var ui = new TaskRunLock(_workspace, _ => true, () => 99, _clock);
        using var uiLock = ui.AcquireTriage("demo", "2", "web UI triage");
        var gate = new TaskCompletionSource();
        var run = RunAsync(async id =>
        {
            if (id == "1")
            {
                await gate.Task;
            }

            return Done(id);
        }, new TaskRunLock(_workspace, _ => true, () => 1, _clock));

        await _idle.NextAsync((queued, running) => queued.Contains("2") && running == 0, "the background step to have passed over task 2");
        Assert.Equal(0, Triages("2"));
        gate.SetResult();
        await run;

        // Task 2's own run does not triage it either: the other process still holds it.
        Assert.Equal(0, Triages("2"));
    }

    [Fact]
    public async Task Each_background_triage_counts_against_the_budget_and_an_exhausted_budget_ends_the_background_step()
    {
        _config = _config with { Budget = new PoolBudgetConfig { MaxAgentRuns = 2 } };
        _pool.Add("1");
        _pool.Add("2");
        _pool.Add("3");
        _tasks.Untriaged.UnionWith(["2", "3"]);
        var gate = new TaskCompletionSource();
        var run = RunAsync(async id =>
        {
            if (id == "1")
            {
                await gate.Task;
            }

            return Done(id);
        });

        // Task 1's implement run and the background triages share the two agent runs the budget allows.
        await Wait.UntilAsync(() => Triages("2") == 1, "task 2 to be triaged");
        gate.SetResult();
        var result = await run;

        Assert.Equal(2, result.AgentRuns);
        Assert.NotNull(result.StoppedBecause);
    }
}
