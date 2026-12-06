using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>A pool run whose agent fails at once says so (#606): no "All tasks were worked", the reason, one stop.</summary>
public sealed class PoolAgentFailureTests : IDisposable
{
    private const string NotLoggedIn = "Claude Code reported an error (success, api_error): Not logged in - Please run /login";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly PoolRunEventStore _events;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 11, 30, 13, 0, 0, TimeSpan.Zero));

    public PoolAgentFailureTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
        _events = new PoolRunEventStore(_workspace);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private static ImplementResult Result(string id, ImplementOutcome outcome, string message = "ok") => new(id, outcome, message, "autopilot/" + id);

    private Task<PoolRunResult> RunAsync(Func<string, Task<ImplementResult>> agent, params string[] ids)
    {
        foreach (var id in ids)
        {
            _pool.Add(id);
        }

        var runner = new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false, () => 1, _clock), "demo", (id, _) => agent(id),
            new PoolRunOptions
            {
                Config = () => new PoolConfig(),
                State = _state,
                Events = _events,
                Tasks = new FakeTasks(),
                TaskLock = new TaskRunLock(_workspace, _ => false, () => 1, _clock),
                Clock = _clock,
                IsProcessAlive = _ => false,
                CurrentPid = () => 1,
                PollInterval = TimeSpan.FromMilliseconds(20),
                HeartbeatInterval = TimeSpan.FromMilliseconds(20),
            });
        return runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);
    }

    private IReadOnlyList<PoolRunEventRecord> Events() => _events.Read(_events.LatestRunId()!);

    [Fact]
    public async Task An_agent_that_fails_at_once_is_recorded_not_worked_and_the_run_does_not_say_all_tasks_were_worked()
    {
        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Failed, "\nTraceback\nboom: the agent crashed")), "1");

        Assert.Empty(result.Done);
        var events = Events();
        var failed = Assert.Single(events, e => e.Event == PoolRunEvent.AgentFailed);
        Assert.Equal("1", failed.TaskId);
        Assert.Equal("Traceback", failed.Detail);
        Assert.DoesNotContain(events, e => e.Event == PoolRunEvent.WorkFinished);
        var fail = Assert.Single(events, e => e.Event == PoolRunEvent.Fail);
        Assert.Contains("The agent could not run", fail.Detail, StringComparison.Ordinal);
        Assert.Equal(PoolRunStatus.Failed, PoolRunStatusFolder.Fold(events).State.Status);
        Assert.Equal("Traceback", _state.AgentFailures()["1"]);
    }

    [Fact]
    public async Task A_sign_in_error_stops_the_run_once_and_the_other_tasks_are_not_started()
    {
        var started = new List<string>();
        var result = await RunAsync(id =>
        {
            lock (started) { started.Add(id); }
            return Task.FromResult(Result(id, ImplementOutcome.Failed, NotLoggedIn));
        }, "1", "2", "3");

        Assert.Single(started);
        Assert.NotNull(result.StoppedBecause);
        var events = Events();
        var failed = Assert.Single(events, e => e.Event == PoolRunEvent.AgentFailed);
        Assert.Contains("not signed in", failed.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(events, e => e.Event == PoolRunEvent.WorkFinished);
        Assert.Contains("Claude Code is not signed in", failed.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_triage_inside_the_run_that_is_not_logged_in_is_an_agent_failure_not_a_question_for_a_person()
    {
        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.NotReady, NotLoggedIn)), "1");

        Assert.Empty(result.Done);
        Assert.Contains(Events(), e => e.Event == PoolRunEvent.AgentFailed);
        Assert.DoesNotContain(Events(), e => e.Event == PoolRunEvent.WorkFinished);
    }

    [Fact]
    public async Task A_normal_run_is_unchanged()
    {
        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)), "1", "2");

        Assert.Equal(2, result.Done.Count);
        var events = Events();
        Assert.DoesNotContain(events, e => e.Event is PoolRunEvent.AgentFailed or PoolRunEvent.Fail);
        Assert.Contains(events, e => e.Event == PoolRunEvent.WorkFinished);
        Assert.Empty(_state.AgentFailures());
    }

    [Fact]
    public void The_reason_is_the_first_useful_line_and_an_empty_output_has_a_fixed_text()
    {
        Assert.Equal("boom", AgentFailure.FirstUsefulLine("\n   \n  at Foo.Bar()\nboom\nlater"));
        Assert.Equal("The agent ended with an error and no output.", AgentFailure.FirstUsefulLine("  "));
        Assert.True(AgentFailure.Describe(NotLoggedIn) is { Environment: true, SignIn: true });
        Assert.True(AgentFailure.Describe("exit code 1") is { Environment: false, SignIn: false });
    }

    [Fact]
    public void A_task_whose_agent_failed_shows_failed_to_start_in_the_queue()
    {
        var wait = PoolWaiting.Classify("1", "not triaged", null, null, null, false, "Claude Code is not signed in.");

        Assert.Equal(PoolWaitCodes.AgentFailed, wait.Code);
        Assert.Equal("failed to start", wait.Text);
        Assert.Equal("the pool triages it when its turn comes", PoolWaiting.Classify("1", "not triaged", null, null, null, false).Text);
    }

    [Fact]
    public void A_failed_task_the_running_pool_will_retry_waits_for_a_slot_and_not_for_a_person()
    {
        var slot = new PoolSlot("1", "waiting", "all 4 slot(s) are busy", DateTimeOffset.UnixEpoch);

        var wait = PoolWaiting.Classify("1", "ready", null, slot, null, false, "The gate timed out after 30 minutes.");

        Assert.NotEqual(PoolWaitGroup.You, wait.Group);
        Assert.NotEqual(PoolWaitCodes.AgentFailed, wait.Code);
    }
}
