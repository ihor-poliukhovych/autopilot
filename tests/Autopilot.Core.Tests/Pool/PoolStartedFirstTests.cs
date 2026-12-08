using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0075: tasks whose pipeline has started run before tasks that have not; dependencies still hold.</summary>
public sealed class PoolStartedFirstTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 7, 1, 0, 0, TimeSpan.Zero));
    private readonly FakeTasks _tasks = new();
    private PoolConfig _config = new() { Unattended = true, Concurrency = 1 };

    public PoolStartedFirstTests()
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

    private void Queue(params string[] ids)
    {
        foreach (var id in ids)
        {
            _pool.Add(id);
        }
    }

    /// <summary>Marks the task as started the way the pool records it: an implement run counted against the budget.</summary>
    private void Started(string id, string kind = "implement") => _state.CountAgentRun(id, kind, _clock.GetUtcNow().AddMinutes(-30));

    private async Task<List<string>> RunAsync()
    {
        var order = new List<string>();
        await new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            (id, _) =>
            {
                lock (order) { order.Add(id); }
                return Task.FromResult(new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id));
            },
            new PoolRunOptions
            {
                Config = () => _config,
                Master = new FakeMaster(),
                Tasks = _tasks,
                State = _state,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                Events = new PoolRunEventStore(_workspace, "demo"),
                PollInterval = TimeSpan.FromMilliseconds(20),
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None).NotCrashedAsync();
        return order;
    }

    [Fact]
    public void Started_tasks_go_first_and_each_group_keeps_its_list_order()
    {
        Assert.Equal(["2", "4", "1", "3", "5"], PoolOrder.StartedFirst(["1", "2", "3", "4", "5"], new HashSet<string> { "4", "2" }));
        Assert.Equal(["1", "2"], PoolOrder.StartedFirst(["1", "2"], new HashSet<string>()));
    }

    [Fact]
    public void A_task_has_started_when_a_step_after_triage_ran_or_its_slot_was_interrupted()
    {
        Started("1");
        Started("2", "retry");
        Started("3", "research");
        _state.CountAgentRun("4", "triage", _clock.GetUtcNow());
        _state.CountAgentRun("5", "master", _clock.GetUtcNow());
        _state.SetSlot("6", PoolOrder.InterruptedState, "The run was interrupted.", _clock.GetUtcNow());
        _state.SetSlot("7", "waiting", "all 1 slot(s) are busy", _clock.GetUtcNow());
        new PoolStateStore(_workspace, "other").CountAgentRun("8", "implement", _clock.GetUtcNow());

        Assert.Equal(["1", "2", "3", "6"], _state.StartedTasks().Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_pool_list_in_run_order_marks_the_started_tasks_and_keeps_their_positions()
    {
        Queue("1", "2", "3");
        Started("3");

        var entries = _pool.RunOrder(_state.StartedTasks());

        Assert.Equal(["3", "1", "2"], entries.Select(e => e.WorkItemId));
        Assert.Equal([3, 1, 2], entries.Select(e => e.Position));
        Assert.Equal([true, false, false], entries.Select(e => e.Started));
    }

    [Fact]
    public async Task A_started_task_behind_untouched_ones_is_picked_first()
    {
        Queue("1", "2", "3");
        Started("3");

        Assert.Equal(["3", "1", "2"], await RunAsync());
    }

    [Fact]
    public async Task Two_started_tasks_keep_their_list_order()
    {
        Queue("1", "2", "3", "4");
        Started("4");
        Started("2");

        Assert.Equal(["2", "4", "1", "3"], await RunAsync());
    }

    [Fact]
    public async Task A_started_task_still_waits_for_the_task_it_depends_on()
    {
        Queue("1", "2", "3");
        Started("3");
        _tasks.Infos["3"] = new PoolTaskInfo("Three", string.Empty, ["src/c/**"], ["1"], PathSource: PathSource.Triage);

        // 3 is looked at first but waits for 1; once 1 is merged, 3 goes before the untouched 2.
        Assert.Equal(["1", "3", "2"], await RunAsync());
    }
}
