using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>A usage limit is a pause, not an error: what the run, the events and the report say about it (D-063).</summary>
public sealed class PoolUsageLimitShownAsPauseTests : IDisposable
{
    private const string Limit = "Claude Code reported an error (success, api_error): You've hit your 5-hour limit · resets 7pm (UTC)";

    private static readonly DateTimeOffset At1622 = new(2026, 11, 29, 16, 22, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Reset = new(2026, 11, 29, 19, 0, 0, TimeSpan.Zero);

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly PoolRunEventStore _events;
    private readonly PoolRunHistoryStore _history;
    private readonly FakeTasks _tasks = new();
    private readonly FakeTimeProvider _clock = TestClock.At(At1622);

    public PoolUsageLimitShownAsPauseTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
        _events = new PoolRunEventStore(_workspace);
        _history = new PoolRunHistoryStore(_workspace);
        _pool.Add("1");
        _pool.Add("2");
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

    private Task<PoolRunResult> RunAsync(Func<string, Task<ImplementResult>> implement) =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false, () => 1, _clock), "demo", (id, _) => implement(id),
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Unattended = true },
                State = _state,
                Events = _events,
                History = _history,
                Tasks = _tasks,
                Master = new FakeMaster(),
                TaskLock = new TaskRunLock(_workspace, _ => false, () => 1, _clock),
                Clock = _clock,
                IsProcessAlive = _ => false,
                CurrentPid = () => 1,
                PollInterval = TimeSpan.FromMilliseconds(20),
                HeartbeatInterval = TimeSpan.FromMilliseconds(20),
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

    private IReadOnlyList<PoolRunEventRecord> Events() => _events.Read(_events.LatestRunId()!);

    [Fact]
    public async Task A_limit_in_triage_keeps_the_tasks_as_they_were_and_the_same_task_runs_after_Resume_now()
    {
        _tasks.Untriaged.Add("1");
        _tasks.Retriage = _ => new PoolTriage(PoolTriageState.Missing, "The triage agent failed: " + Limit);
        var implemented = new List<string>();
        Task<ImplementResult> Implement(string id)
        {
            lock (implemented) { implemented.Add(id); }
            return Task.FromResult(Result(id, ImplementOutcome.Published));
        }

        await RunAsync(Implement);

        Assert.Empty(implemented);
        Assert.Equal(["1", "2"], _pool.List().Select(e => e.WorkItemId));
        Assert.Empty(_state.Parked());
        Assert.Empty(_state.AgentFailures());
        Assert.Equal(0, _state.Failures("1"));
        Assert.Empty(_tasks.Answers);
        Assert.Equal(Reset, _state.CurrentPause()!.RetryAt);

        // "Resume now" lifts the pause; the next run starts with the same task.
        Assert.True(_state.Resume());
        _tasks.Retriage = _ => new PoolTriage(PoolTriageState.AgentReady, "Clear.");
        var second = await RunAsync(Implement);

        Assert.Equal("1", implemented[0]);
        Assert.Equal(["1", "2"], second.Done.Select(d => d.WorkItemId).Order());
    }

    [Fact]
    public async Task The_pause_event_and_the_report_name_the_reason_and_the_length()
    {
        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Failed, Limit)));

        var pause = Assert.Single(Events(), e => e.Event == PoolRunEvent.PauseInfrastructure);
        Assert.Equal($"{UsageLimit.Reason} Paused until 19:00, 158 minutes.", pause.Detail);
        var report = await File.ReadAllTextAsync(result.ReportPath!);
        Assert.Contains(UsageLimit.Reason, report, StringComparison.Ordinal);
        Assert.Contains("The pool is paused until 19:00, 158 minutes.", report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_run_a_limit_stopped_stays_paused_and_is_never_shown_as_failed()
    {
        await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Failed, Limit)));

        var events = Events();
        Assert.DoesNotContain(events, e => e.Event is PoolRunEvent.AgentFailed or PoolRunEvent.Fail or PoolRunEvent.WorkFinished);
        Assert.Equal(PoolRunState.Running(PoolRunSubStatus.PausedInfrastructure), PoolRunStatusFolder.Fold(events).State);
        Assert.Equal(PoolRunEnd.Paused, Assert.Single(_history.List("demo")).EndState);
    }

    [Fact]
    public async Task The_run_after_the_reset_records_how_long_the_pause_that_ended_was()
    {
        await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Failed, Limit)));
        _clock.Advance(Reset.AddMinutes(1) - At1622);

        await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        var ended = Assert.Single(Events(), e => e.Event == PoolRunEvent.PauseInfrastructure);
        Assert.Equal($"{UsageLimit.Reason} Paused until 19:00, 158 minutes.", ended.Detail);
    }

    private const string Unknown = "Claude Code reported an error (error_during_execution, unknown): The widget exploded";

    private static ImplementResult Other(string id, string message) => Result(id, ImplementOutcome.Failed, message) with { Kind = AgentFailureKind.Other };

    [Fact]
    public async Task One_task_failing_with_an_unrecognised_error_fails_and_uses_a_retry_without_a_pause()
    {
        _pool.Remove("2");
        var runs = 0;
        await RunAsync(id => { runs++; return Task.FromResult(Other(id, Unknown)); });

        Assert.True(runs >= 2);
        Assert.Null(_state.CurrentPause());
        Assert.Contains(_state.Parked(), p => p.WorkItemId == "1");
        Assert.True(_state.Failures("1") >= 1);
    }

    [Fact]
    public async Task The_same_unrecognised_error_in_two_tasks_within_an_hour_pauses_the_pool_and_quotes_it()
    {
        await RunAsync(id => Task.FromResult(Other(id, Unknown)));

        var pause = _state.CurrentPause()!;
        Assert.Contains("The widget exploded", pause.Reason, StringComparison.Ordinal);
        Assert.NotNull(pause.RetryAt);
        Assert.False(PoolStateStore.IsPersonPause(pause));
        Assert.Single(Events(), e => e.Event == PoolRunEvent.PauseInfrastructure && e.Detail!.Contains("The widget exploded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Two_tasks_more_than_an_hour_apart_do_not_pause()
    {
        await RunAsync(id => { _clock.Advance(TimeSpan.FromMinutes(61)); return Task.FromResult(Other(id, Unknown)); });

        Assert.Null(_state.CurrentPause());
    }

    [Fact]
    public async Task A_subtype_the_task_causes_never_counts_toward_the_pause()
    {
        await RunAsync(id => Task.FromResult(Other(id, "Claude Code reported an error (error_max_turns, max_turns): Reached the turn limit")));

        Assert.Null(_state.CurrentPause());
    }

    [Theory]
    [InlineData(1, "until 19:00, 1 minute")]
    [InlineData(97, "until 19:00, 97 minutes")]
    [InlineData(0, "until 19:00, 0 minutes")]
    public void The_length_reads_in_minutes(int minutes, string expected) =>
        Assert.Equal(expected, PoolPause.Length(Reset, Reset.AddMinutes(-minutes), TimeZoneInfo.Utc));

    private static RunRecord Run(string outcome, string? message, string? gate = null) =>
        new(1, "demo", "1", null, At1622.AddMinutes(-5), At1622, outcome, gate, false, false, null, null, null, message);

    private static string LocalTime(DateTimeOffset at) => PoolPause.ResetTime(at, TimeZoneInfo.Local);

    [Theory]
    [InlineData("failed")]
    [InlineData("notready")]
    public void A_run_a_limit_stopped_reads_as_paused_with_the_reset_time(string outcome)
    {
        var run = Run(outcome, "The implementer run failed: " + Limit);

        Assert.True(run.StoppedByUsageLimit);
        Assert.Equal($"Paused: usage limit, resumes at {LocalTime(Reset)}", run.OutcomeText);
    }

    [Fact]
    public void A_limit_message_without_a_time_reads_as_paused_without_one() =>
        Assert.Equal("Paused: usage limit", Run("failed", "Claude usage limit reached").OutcomeText);

    [Theory]
    [InlineData("failed", "The tests failed.", null)]
    [InlineData("published", "A note about the usage limit.", null)]
    [InlineData("failed", "Finding: the test Claude_usage_limit_reached fails.", "rejected")]
    public void Other_runs_keep_their_outcome(string outcome, string message, string? gate) =>
        Assert.Equal(outcome, Run(outcome, message, gate).OutcomeText);

    [Theory]
    [InlineData(AgentRunRoles.Master, false, Limit, true)]
    [InlineData(AgentRunRoles.Triage, false, Limit, true)]
    [InlineData(AgentRunRoles.Approve, false, Limit, false)]
    [InlineData(AgentRunRoles.Builder, false, "The build failed.", false)]
    [InlineData(AgentRunRoles.Builder, true, Limit, false)]
    public void Only_a_failed_agent_step_with_a_limit_message_is_stopped_by_it(string role, bool succeeded, string error, bool expected) =>
        Assert.Equal(expected, new AgentRunRecord(1, "1", null, role, null, null, At1622, At1622, succeeded, TokenUsage.Zero, null, null, error).StoppedByUsageLimit);
}
