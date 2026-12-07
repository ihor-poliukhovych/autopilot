using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Workspace;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>"Pause now" stops the running agents at once; a usage limit asks for a start at its reset time (D-062).</summary>
public sealed class PoolPauseNowTests : IDisposable
{
    private const string FiveHourLimit = "Claude Code reported an error (success, api_error): You've hit your 5-hour limit · resets 7pm (Europe/Warsaw)";

    /// <summary>7pm in Warsaw on the test day: 18:00 UTC (winter time).</summary>
    private static readonly DateTimeOffset Reset = new(2026, 11, 28, 18, 0, 0, TimeSpan.Zero);

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 11, 28, 15, 22, 0, TimeSpan.Zero));
    private PoolConfig _config = new() { Unattended = true, Concurrency = 2 };
    private readonly List<(DateTimeOffset At, int? Limit)> _restarts = [];

    public PoolPauseNowTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
        _pool.Add("1");
        _pool.Add("2");
        _pool.Add("3");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private Task<PoolRunResult> Run(Func<string, CancellationToken, Task<ImplementResult>> implement, int? limit = null, TimeOnly? until = null) =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo", implement,
            new PoolRunOptions
            {
                Config = () => _config,
                Tasks = new FakeTasks(),
                State = _state,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                Until = until,
                PollInterval = TimeSpan.FromMilliseconds(20),
                ScheduleRestart = (at, left, _) =>
                {
                    _restarts.Add((at, left));
                    return Task.FromResult<string?>(null);
                },
            }).RunAsync(limit, Path.Combine(_temp, "report"), CancellationToken.None);

    private static ImplementResult Result(string id, ImplementOutcome outcome, string message = "ok") =>
        new(id, outcome, message, "autopilot/" + id);

    [Fact]
    public async Task Pause_now_stops_the_running_agents_and_keeps_their_tasks_in_the_queue()
    {
        var started = 0;
        var stopped = new List<string>();
        async Task<ImplementResult> Implement(string id, CancellationToken ct)
        {
            Interlocked.Increment(ref started);
            try
            {
                // An agent that would work for much longer than the test waits.
                // pause-allowed: fake agent that works until it is cancelled
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                lock (stopped) { stopped.Add(id); }
                throw;
            }

            return Result(id, ImplementOutcome.Published);
        }

        var run = Run(Implement);
        await Wait.UntilAsync(() => Volatile.Read(ref started) >= 2 || run.IsCompleted, "two agents to start");

        Assert.True(_state.PauseByPerson(_clock.GetUtcNow(), now: true));
        var result = await Wait.ForAsync(run, "the paused pool run to end");

        Assert.Equal(["1", "2"], stopped.Order());
        Assert.Equal(2, started);
        Assert.Contains("paused by a person", result.StoppedBecause, StringComparison.Ordinal);
        Assert.Empty(result.Done);
        Assert.Empty(result.Parked);
        Assert.Empty(result.Rejected);
        Assert.Empty(_state.Parked());
        Assert.Equal(0, _state.Failures("1"));
        Assert.Equal(["1", "2", "3"], _pool.List().Select(e => e.WorkItemId));
        Assert.True(PoolStateStore.IsPersonPause(_state.CurrentPause()!));
        Assert.Empty(_restarts);
    }

    [Fact]
    public void Pause_now_takes_the_place_of_a_pause_that_lets_tasks_finish()
    {
        Assert.True(_state.PauseByPerson(_clock.GetUtcNow()));
        Assert.False(PoolStateStore.StopsRunningTasks(_state.CurrentPause()!));

        Assert.True(_state.PauseByPerson(_clock.GetUtcNow(), now: true));
        Assert.True(PoolStateStore.StopsRunningTasks(_state.CurrentPause()!));
        Assert.True(PoolStateStore.IsPersonPause(_state.CurrentPause()!));

        // The softer pause does not take it back.
        Assert.False(_state.PauseByPerson(_clock.GetUtcNow()));
        Assert.True(PoolStateStore.StopsRunningTasks(_state.CurrentPause()!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_person_pause_takes_the_place_of_a_usage_limit_pause(bool now)
    {
        _state.Pause(UsageLimit.Reason, Reset, _clock.GetUtcNow());

        Assert.True(_state.PauseByPerson(_clock.GetUtcNow(), now));

        Assert.True(PoolStateStore.IsPersonPause(_state.CurrentPause()!));
        Assert.Null(_state.CurrentPause()!.RetryAt);
    }

    [Fact]
    public async Task A_usage_limit_ends_the_run_and_asks_for_a_start_at_the_reset_time()
    {
        var result = await Run((id, _) => Task.FromResult(Result(id, ImplementOutcome.Failed, FiveHourLimit)));

        Assert.NotNull(result.StoppedBecause);
        Assert.Equal((Reset, (int?)null), Assert.Single(_restarts));
        Assert.Equal(["1", "2", "3"], _pool.List().Select(e => e.WorkItemId));
    }

    [Fact]
    public async Task A_usage_limit_leaves_the_attempt_and_run_counters_unchanged()
    {
        // ADR 0059: the agent never worked, so the run reserved for it is given back and no failure is counted.
        _pool.Remove("2");
        _pool.Remove("3");
        _config = _config with { Concurrency = 1 };

        await Run((id, _) => Task.FromResult(Result(id, ImplementOutcome.Failed, FiveHourLimit)));

        Assert.Equal(0, _state.Failures("1"));
        Assert.Equal(0, _state.AgentRunsInLastDay(_clock.GetUtcNow()));
        Assert.Empty(_state.TaskRuns("1"));
        Assert.Equal(Reset, _state.CurrentPause()!.RetryAt);
        Assert.Equal(["1"], _pool.List().Select(e => e.WorkItemId));
    }

    [Fact]
    public async Task A_red_base_parks_the_task_without_a_retry()
    {
        _pool.Remove("2");
        _pool.Remove("3");
        _config = _config with { Concurrency = 1 };
        var calls = 0;

        await Run((id, _) =>
        {
            calls++;
            return Task.FromResult(Result(id, ImplementOutcome.Failed, "x") with { BaseRedReason = "The base is red: the same tests fail without this task." });
        });

        Assert.Equal(1, calls);
        Assert.Equal(0, _state.Failures("1"));
        var parked = Assert.Single(_state.Parked());
        Assert.Equal(ParkCodes.Name(ParkCode.BaseRed), parked.Code);
        Assert.Contains("base is red", parked.Reason, StringComparison.Ordinal);
        Assert.False(ParkCodes.Of(ParkCode.BaseRed).RecheckPutsBack);
    }

    [Fact]
    public async Task Another_failure_still_counts_its_run()
    {
        _pool.Remove("2");
        _pool.Remove("3");
        _config = _config with { Concurrency = 1 };

        await Run((id, _) => Task.FromResult(Result(id, ImplementOutcome.Failed, "Claude Code reported an error: Not logged in · Please run /login")));

        Assert.Equal(1, _state.AgentRunsInLastDay(_clock.GetUtcNow()));
    }

    [Fact]
    public async Task The_restart_keeps_what_is_left_of_the_task_limit()
    {
        _config = _config with { Concurrency = 1 };

        await Run((id, _) => Task.FromResult(id == "1" ? Result(id, ImplementOutcome.Published) : Result(id, ImplementOutcome.Failed, FiveHourLimit)), limit: 3);

        Assert.Equal(2, Assert.Single(_restarts).Limit);
    }

    [Fact]
    public async Task A_lost_sign_in_asks_for_no_restart()
    {
        await Run((id, _) => Task.FromResult(Result(id, ImplementOutcome.Failed, "Claude Code reported an error: Not logged in · Please run /login")));

        Assert.NotNull(_state.CurrentPause());
        Assert.Empty(_restarts);
    }

    [Fact]
    public async Task A_reset_after_the_stop_time_asks_for_no_restart()
    {
        await Run((id, _) => Task.FromResult(Result(id, ImplementOutcome.Failed, FiveHourLimit)), until: new TimeOnly(17, 0));

        Assert.Equal(Reset, _state.CurrentPause()!.RetryAt);
        Assert.Empty(_restarts);
    }

    [Theory]
    [InlineData(-1, LimitRestart.TooEarly)]
    [InlineData(0, LimitRestart.Run)]
    [InlineData(600, LimitRestart.Run)]
    public void The_restart_runs_only_after_the_reset(int minutesAfterReset, LimitRestart expected)
    {
        var pause = new PoolPause(UsageLimit.Reason, Reset, _clock.GetUtcNow());

        Assert.Equal(expected, UsageLimitRestart.Decide(pause, Reset.AddMinutes(minutesAfterReset)));
    }

    [Fact]
    public void The_restart_has_nothing_to_do_once_the_limit_pause_is_gone()
    {
        Assert.Equal(LimitRestart.Obsolete, UsageLimitRestart.Decide(null, Reset));
        Assert.Equal(LimitRestart.Obsolete, UsageLimitRestart.Decide(new PoolPause(PoolStateStore.PersonPauseReason, null, Reset), Reset));
        Assert.Equal(LimitRestart.Obsolete, UsageLimitRestart.Decide(new PoolPause("Budget used up.", Reset, Reset), Reset));
    }
}
