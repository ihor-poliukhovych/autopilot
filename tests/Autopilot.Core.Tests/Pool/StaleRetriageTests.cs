using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Triage;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Task 907: a task refused because its text changed is triaged again by the pool, within the cap and the budget.</summary>
public sealed class StaleRetriageTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 8, 1, 0, 0, TimeSpan.Zero));
    private readonly FakeTasks _tasks = new();
    private PoolConfig _config = new() { Unattended = true };

    public StaleRetriageTests()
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

    // The implementer refuses as stale this many times, then publishes.
    private Task<PoolRunResult> RunAsync(string id, int staleTimes, int cap = 20)
    {
        _pool.Add(id);
        var calls = 0;
        var runner = new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            (task, _) => Task.FromResult(calls++ < staleTimes
                ? new ImplementResult(task, ImplementOutcome.NotReady, StaleTriageText.Message(task), "autopilot/" + task)
                : new ImplementResult(task, ImplementOutcome.Published, "ok", "autopilot/" + task)),
            new PoolRunOptions
            {
                Config = () => _config,
                Master = new FakeMaster(),
                Tasks = _tasks,
                State = _state,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
                StaleRetriageMax = () => cap,
            });
        return runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);
    }

    [Fact]
    public async Task A_task_parked_only_because_its_text_changed_is_triaged_again_and_runs_when_agent_ready()
    {
        var result = await RunAsync("1", staleTimes: 1);

        Assert.Equal(["1"], _tasks.Triaged);
        Assert.Single(result.Done);
        Assert.Empty(_state.Parked());
    }

    [Fact]
    public async Task A_needs_human_result_after_the_retriage_is_a_question_not_the_stale_parking()
    {
        _tasks.Retriage = _ => new PoolTriage(PoolTriageState.NeedsHuman, "Which database?");

        await RunAsync("1", staleTimes: 5);

        var parked = Assert.Single(_state.Parked());
        Assert.Contains("Which database?", parked.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("changed since it was triaged", parked.Reason, StringComparison.Ordinal);
        Assert.NotEqual(ParkCodes.Name(ParkCode.StaleTriage), parked.Code);
        Assert.NotEqual(ParkCodes.Name(ParkCode.NotMadeReady), parked.Code);
    }

    [Fact]
    public async Task The_retriage_counts_as_an_agent_run_and_stops_at_the_cap()
    {
        var result = await RunAsync("1", staleTimes: 10, cap: 2);

        Assert.Equal(2, _tasks.Triaged.Count);
        Assert.Equal(2, _state.AgentRunsInLastDay(_clock.GetUtcNow(), "stale-retriage"));
        var parked = Assert.Single(_state.Parked());
        Assert.Equal(ParkCodes.Name(ParkCode.StaleTriage), parked.Code);
        Assert.Empty(result.Done);
    }

    [Fact]
    public async Task The_retriage_does_not_start_when_the_agent_run_budget_is_used_up()
    {
        _config = _config with { Budget = new PoolBudgetConfig { MaxAgentRuns = 1 } };

        await RunAsync("1", staleTimes: 3);

        Assert.Empty(_tasks.Triaged);
        Assert.Equal(0, _state.AgentRunsInLastDay(_clock.GetUtcNow(), "stale-retriage"));
    }
}
