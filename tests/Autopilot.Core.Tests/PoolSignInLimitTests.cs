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

/// <summary>A usage limit takes one sign-in out of the rotation; the pool pauses only when every sign-in is out (ADR 0074).</summary>
public sealed class PoolSignInLimitTests : IDisposable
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
    private readonly Autopilot.Core.Workspace.ClaudeSignInRotation _rotation;

    public PoolSignInLimitTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
        _events = new PoolRunEventStore(_workspace);
        _history = new PoolRunHistoryStore(_workspace);
        _pool.Add("1");
        var signIns = new Autopilot.Core.Workspace.ClaudeSignIns(new Autopilot.Core.Workspace.WorkspaceSettings(_workspace));
        signIns.Add("one", Path.Combine(_temp, "one"));
        signIns.Add("two", Path.Combine(_temp, "two"));
        _rotation = new Autopilot.Core.Workspace.ClaudeSignInRotation(_workspace, _clock);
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
                SignIns = _rotation,
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

    [Fact]
    public async Task A_limit_on_one_sign_in_does_not_pause_the_pool_and_is_no_failure_or_retry()
    {
        var calls = 0;
        var result = await RunAsync(id =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                _rotation.MarkLimited("one", Reset, UsageLimit.Reason);
                return Task.FromResult(Result(id, ImplementOutcome.Failed, Limit));
            }

            return Task.FromResult(Result(id, ImplementOutcome.Published));
        });

        Assert.Equal(2, calls);
        Assert.Equal(["1"], result.Done.Select(d => d.WorkItemId));
        Assert.Null(_state.CurrentPause());
        Assert.Equal(0, _state.Failures("1"));
        Assert.Empty(_state.AgentFailures());
        Assert.Empty(_state.Parked());
        Assert.DoesNotContain(_events.Read(_events.LatestRunId()!), e => e.Event is PoolRunEvent.AgentFailed or PoolRunEvent.PauseInfrastructure);
    }

    [Fact]
    public async Task When_both_sign_ins_are_at_their_limit_the_pool_pauses_until_the_earlier_reset()
    {
        var calls = 0;
        await RunAsync(id =>
        {
            calls++;
            _rotation.MarkLimited("one", Reset, UsageLimit.Reason);
            _rotation.MarkLimited("two", Reset.AddHours(2), UsageLimit.Reason);
            return Task.FromResult(Result(id, ImplementOutcome.Failed, Limit));
        });

        Assert.Equal(1, calls);
        var pause = _state.CurrentPause()!;
        Assert.Equal(UsageLimit.Reason, pause.Reason);
        Assert.Equal(Reset, pause.RetryAt);
        Assert.Equal(["1"], _pool.List().Select(e => e.WorkItemId));
        Assert.Equal(0, _state.Failures("1"));
    }

    [Fact]
    public async Task A_failure_that_took_no_sign_in_out_cannot_loop()
    {
        var calls = 0;
        await RunAsync(id =>
        {
            calls++;
            return Task.FromResult(Result(id, ImplementOutcome.Failed, Limit));
        });

        Assert.True(calls <= 3);
        Assert.NotNull(_state.CurrentPause());
    }

    [Fact]
    public async Task A_lost_login_on_one_sign_in_goes_on_with_the_other_and_pausing_the_pool_ends_with_Resume_clearing_it()
    {
        _rotation.MarkLost("one", "lost");
        _rotation.MarkLost("two", "lost");
        Assert.False(_rotation.AnyAvailable());

        _state.Pause("Claude Code is not signed in.", null, _clock.GetUtcNow());
        Assert.True(_state.Resume());

        Assert.True(_rotation.AnyAvailable());
    }
}
