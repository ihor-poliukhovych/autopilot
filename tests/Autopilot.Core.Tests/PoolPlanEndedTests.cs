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

/// <summary>A sign-in whose plan ended is skipped and comes back by itself; the pool pauses only when no sign-in can be used (ADR 0349).</summary>
public sealed class PoolPlanEndedTests : IDisposable
{
    private const string Sentence = "Claude Code can't use your Claude subscription, usually because your plan has ended or a payment is past due";

    private static readonly DateTimeOffset Now = new(2026, 11, 29, 16, 22, 0, TimeSpan.Zero);

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly PoolRunEventStore _events;
    private readonly FakeTasks _tasks = new();
    private readonly FakeMaster _master = new();
    private readonly FakeTimeProvider _clock = TestClock.At(Now);
    private readonly ClaudeSignIns _signIns;
    private readonly ClaudeSignInRotation _rotation;
    private readonly List<DateTimeOffset> _restarts = [];

    private static string Error => PlanEnded.ErrorText(Sentence);

    public PoolPlanEndedTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
        _events = new PoolRunEventStore(_workspace);
        _pool.Add("1");
        _signIns = new ClaudeSignIns(new WorkspaceSettings(_workspace));
        _rotation = new ClaudeSignInRotation(_workspace, _clock);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private void TwoSignIns()
    {
        _signIns.Add("one", Path.Combine(_temp, "one"));
        _signIns.Add("two", Path.Combine(_temp, "two"));
    }

    private static ImplementResult Result(string id, ImplementOutcome outcome, string message = "ok", AgentFailureKind? kind = null) =>
        new(id, outcome, message, "autopilot/" + id, Kind: kind);

    private Task<PoolRunResult> RunAsync(Func<string, ImplementResult> implement) =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false, () => 1, _clock), "demo", (id, _) => Task.FromResult(implement(id)),
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Unattended = true },
                State = _state,
                Events = _events,
                History = new PoolRunHistoryStore(_workspace),
                Tasks = _tasks,
                Master = _master,
                TaskLock = new TaskRunLock(_workspace, _ => false, () => 1, _clock),
                Clock = _clock,
                IsProcessAlive = _ => false,
                CurrentPid = () => 1,
                PollInterval = TimeSpan.FromMilliseconds(20),
                HeartbeatInterval = TimeSpan.FromMilliseconds(20),
                SignIns = _rotation,
                ScheduleRestart = (at, _, _) =>
                {
                    _restarts.Add(at);
                    return Task.FromResult<string?>(null);
                },
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

    private void NoFailureOfTheTask()
    {
        Assert.Equal(0, _state.Failures("1"));
        Assert.Empty(_state.AgentFailures());
        Assert.Empty(_state.Parked());
        Assert.DoesNotContain(_events.Read(_events.LatestRunId()!), e => e.Event is PoolRunEvent.AgentFailed);
    }

    [Theory]
    [InlineData("The implementer run failed: ", AgentFailureKind.PlanEnded)]
    [InlineData("The implementer run of the goal check failed: ", null)]
    public async Task One_ended_plan_does_not_pause_the_pool_and_is_no_failure_or_retry(string prefix, AgentFailureKind? kind)
    {
        TwoSignIns();
        var calls = 0;

        var result = await RunAsync(id =>
        {
            if (++calls == 1)
            {
                _rotation.MarkPlanEnded("one");
                return Result(id, ImplementOutcome.Failed, prefix + Error, kind);
            }

            return Result(id, ImplementOutcome.Published);
        });

        Assert.Equal(2, calls);
        Assert.Equal(["1"], result.Done.Select(d => d.WorkItemId));
        Assert.Null(_state.CurrentPause());
        NoFailureOfTheTask();
    }

    [Fact]
    public async Task An_ended_plan_in_triage_is_triaged_again_on_the_other_sign_in()
    {
        TwoSignIns();
        _tasks.Untriaged.Add("1");
        var triages = 0;
        _tasks.Retriage = _ =>
        {
            if (++triages > 1)
            {
                return new PoolTriage(PoolTriageState.AgentReady, "Clear.");
            }

            _rotation.MarkPlanEnded("one");
            return new PoolTriage(PoolTriageState.Missing, "The triage agent failed: " + Error);
        };

        var result = await RunAsync(id => Result(id, ImplementOutcome.Published));

        Assert.Equal(2, triages);
        Assert.Equal(["1"], result.Done.Select(d => d.WorkItemId));
        Assert.Null(_state.CurrentPause());
        NoFailureOfTheTask();
    }

    [Fact]
    public async Task An_ended_plan_in_the_failure_analysis_does_not_pause_the_pool_while_another_sign_in_works()
    {
        TwoSignIns();
        var calls = 0;
        _master.Classify = _ =>
        {
            _rotation.MarkPlanEnded("one");
            return new FailureVerdict(FailureKind.Infrastructure, string.Empty, Error, null);
        };

        var result = await RunAsync(id => ++calls == 1 ? Result(id, ImplementOutcome.Failed, "The tests failed.") : Result(id, ImplementOutcome.Published));

        Assert.Equal(["1"], result.Done.Select(d => d.WorkItemId));
        Assert.Null(_state.CurrentPause());
    }

    [Fact]
    public async Task When_no_sign_in_can_be_used_the_pool_pauses_with_the_reason_and_starts_again_by_itself()
    {
        TwoSignIns();

        await RunAsync(id =>
        {
            _rotation.MarkPlanEnded("one");
            _rotation.MarkLost("two", "lost");
            return Result(id, ImplementOutcome.Failed, "The implementer run failed: " + Error, AgentFailureKind.PlanEnded);
        });

        var pause = _state.CurrentPause()!;
        Assert.Equal(PlanEnded.Reason, pause.Reason);
        Assert.Equal(Now + PlanEnded.RecheckWait, pause.RetryAt);
        Assert.Equal([Now + PlanEnded.RecheckWait], _restarts);
        Assert.Equal(["1"], _pool.List().Select(e => e.WorkItemId));
        NoFailureOfTheTask();
        Assert.Equal(LimitRestart.TooEarly, UsageLimitRestart.Decide(pause, Now));
        Assert.Equal(LimitRestart.Run, UsageLimitRestart.Decide(pause, Now + PlanEnded.RecheckWait));
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(120, true)]
    public async Task With_a_limit_and_an_ended_plan_the_pause_gives_the_reason_of_the_one_that_ends_first(int limitMinutes, bool plan)
    {
        TwoSignIns();

        await RunAsync(id =>
        {
            _rotation.MarkPlanEnded("one");
            _rotation.MarkLimited("two", Now.AddMinutes(limitMinutes), UsageLimit.Reason);
            return Result(id, ImplementOutcome.Failed, "The implementer run failed: " + Error, AgentFailureKind.PlanEnded);
        });

        var pause = _state.CurrentPause()!;
        Assert.Equal(plan, pause.IsPlanEnded);
        Assert.Equal(!plan, pause.IsUsageLimit);
        Assert.Equal(plan ? Now + PlanEnded.RecheckWait : Now.AddMinutes(limitMinutes), pause.RetryAt);
    }

    [Fact]
    public async Task With_the_one_default_sign_in_the_pool_pauses_until_the_next_try()
    {
        await RunAsync(id => Result(id, ImplementOutcome.Failed, "The implementer run failed: " + Error, AgentFailureKind.PlanEnded));

        var pause = _state.CurrentPause()!;
        Assert.Equal(PlanEnded.Reason, pause.Reason);
        Assert.Equal(Now + PlanEnded.RecheckWait, pause.RetryAt);
        NoFailureOfTheTask();
    }

    [Fact]
    public void A_skipped_sign_in_is_tried_again_after_the_wait_and_named_until_a_run_on_it_works()
    {
        TwoSignIns();
        _rotation.MarkPlanEnded("one");

        Assert.All(Enumerable.Range(0, 4), _ => Assert.Equal("two", _rotation.Next().Name));
        _clock.Advance(PlanEnded.RecheckWait - TimeSpan.FromMinutes(1));
        Assert.Equal("two", _rotation.Next().Name);
        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Contains("one", Enumerable.Range(0, 2).Select(_ => _rotation.Next().Name));

        Assert.Equal(["one"], _rotation.PlansEnded().Keys);
        _rotation.MarkWorking("one");
        Assert.Empty(_rotation.PlansEnded());
    }

    [Fact]
    public void Resuming_the_pool_tries_an_ended_plan_at_once_and_a_working_check_ends_it()
    {
        TwoSignIns();
        _rotation.MarkPlanEnded("one");

        _state.Resume();
        Assert.Empty(_rotation.Out());
        Assert.Equal(["one"], _rotation.PlansEnded().Keys);

        _rotation.ClearLostLogin("one");
        Assert.Empty(_rotation.PlansEnded());
    }

    [Theory]
    [InlineData("The gate passed, but a test failed: the log says " + Sentence)]
    [InlineData("The task text says: " + PlanEnded.Reason)]
    [InlineData("A test failed.\nThe implementer run failed: " + PlanEnded.Reason)]
    [InlineData("The test \"run failed: " + PlanEnded.Reason + "\" is red")]
    [InlineData("Claude Code reported an error (success, api_error): API Error: 500")]
    public void A_text_that_only_quotes_the_message_is_no_account_problem(string text)
    {
        Assert.Null(InfrastructureErrors.Classify(text));
        Assert.NotEqual(StepFailureKind.UsageLimit, StepFailures.Classify(Result("1", ImplementOutcome.Failed, text)));
    }

    [Fact]
    public void A_person_pause_takes_the_place_of_an_ended_plan_pause_and_a_shorter_pause_does_not()
    {
        _state.Pause(PlanEnded.Reason, Now.AddMinutes(30), Now);
        _state.Pause("The Claude service is overloaded. Try again later.", Now.AddMinutes(5), Now);
        Assert.True(_state.CurrentPause()!.IsPlanEnded);

        Assert.True(_state.PauseByPerson(Now));
        Assert.True(PoolStateStore.IsPersonPause(_state.CurrentPause()!));
    }
}
