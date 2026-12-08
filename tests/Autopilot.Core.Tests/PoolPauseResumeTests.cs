using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>
/// #664: a running pool leaves an infrastructure pause by itself (its time passes, or a person removes it) and starts
/// new tasks. #663: while paused, waiting tasks and the self-check name the pause.
/// </summary>
public sealed class PoolPauseResumeTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly PoolRunEventStore _events;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 2, 18, 0, 0, TimeSpan.Zero));
    private int _failures;
    private int _configReads;
    private double? _usage;
    private Func<double?>? _usageOf;

    // When set, task 1 finishes only after two tasks have started, so its free slot is never seen before task 2 counts.
    private TaskCompletionSource? _twoStarted;
    private readonly PoolConfig _config = new() { Unattended = true, Concurrency = 2 };

    public PoolPauseResumeTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
        _events = new PoolRunEventStore(_workspace, "demo");
        foreach (var id in new[] { "1", "2", "3" })
        {
            _pool.Add(id);
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    // Disjoint paths, so task 3 would start next to task 2.
    private static FakeTasks Tasks()
    {
        var tasks = new FakeTasks();
        foreach (var id in new[] { "1", "2", "3" })
        {
            tasks.Infos[id] = new PoolTaskInfo("Task " + id, "Body", ["src/" + id + "/**"], []);
        }

        return tasks;
    }

    /// <summary>Task 1 fails on the network at once; task 2 works until <paramref name="release"/>; task 3 only counts as started.</summary>
    private Task<PoolRunResult> Run(TaskCompletionSource release, List<string> started) =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            async (id, ct) =>
            {
                lock (started)
                {
                    started.Add(id);
                    if (started.Count >= 2)
                    {
                        _twoStarted?.TrySetResult();
                    }
                }

                if (id == "1" && Interlocked.Increment(ref _failures) == 1)
                {
                    return new ImplementResult(id, ImplementOutcome.Failed, "The service is overloaded", "autopilot/" + id);
                }

                if (id == "1" && _twoStarted is { } both)
                {
                    await both.Task.WaitAsync(ct);
                }

                if (id == "2")
                {
                    await release.Task.WaitAsync(ct);
                }

                return new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id);
            },
            new PoolRunOptions
            {
                Config = () => Read(_config),
                Tasks = Tasks(),
                State = _state,
                Events = _events,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
                UsagePercent = () => _usageOf?.Invoke(),
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

    private async Task<(Task<PoolRunResult> Run, TaskCompletionSource Release, List<string> Started)> PausedRunAsync()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new List<string>();
        var run = Run(release, started);
        await Wait.UntilAsync(() => _state.CurrentPause() is not null, "the infrastructure pause");
        return (run, release, started);
    }

    private PoolConfig Read(PoolConfig config)
    {
        Interlocked.Increment(ref _configReads);
        return config;
    }

    /// <summary>The pool reads its settings on every turn, so more reads say that it had turns to act in.</summary>
    private Task PoolTurnsAsync(int reads)
    {
        var target = Volatile.Read(ref _configReads) + reads;
        return Wait.UntilAsync(() => Volatile.Read(ref _configReads) >= target, "the pool to take more turns");
    }

    private bool HasEvent(PoolRunEvent evt) => _events.OfKind(evt).Count > 0;

    [Fact]
    public async Task A_run_in_an_infrastructure_pause_starts_new_tasks_when_the_pause_time_passes()
    {
        var (run, release, started) = await PausedRunAsync();
        Assert.DoesNotContain("3", started);

        _clock.Advance(TimeSpan.FromMinutes(31));
        await Wait.UntilAsync(() => { lock (started) { return started.Contains("3"); } }, "task 3 to start after the pause");

        release.SetResult();
        await Wait.ForAsync(run, "the run to end");
        Assert.Null(_state.CurrentPause());
        Assert.True(HasEvent(PoolRunEvent.Resume));
    }

    [Fact]
    public async Task A_run_in_an_infrastructure_pause_starts_new_tasks_when_a_person_removes_the_pause()
    {
        var (run, release, started) = await PausedRunAsync();
        Assert.DoesNotContain("3", started);

        Assert.True(_state.Resume());
        await Wait.UntilAsync(() => { lock (started) { return started.Contains("3"); } }, "task 3 to start after Resume now");

        release.SetResult();
        await Wait.ForAsync(run, "the run to end");
        Assert.True(HasEvent(PoolRunEvent.Resume));
    }

    [Fact]
    public async Task A_run_keeps_waiting_while_the_pause_lasts()
    {
        var (run, release, started) = await PausedRunAsync();
        var text = PoolWaiting.PauseText(_state.CurrentPause()!, _clock.LocalTimeZone);
        await Wait.UntilAsync(() => _state.Slots().Any(s => s.WorkItemId == "3" && s.State == "waiting" && s.Detail == text), "task 3 to wait on the pause");

        // The pause lasts: more turns of the pool still start nothing.
        await PoolTurnsAsync(10);
        lock (started)
        {
            Assert.DoesNotContain("3", started);
        }

        Assert.False(HasEvent(PoolRunEvent.Resume));

        release.SetResult();
        await Wait.ForAsync(run, "the run to end");
    }

    [Fact]
    public async Task A_run_in_a_budget_pause_checks_the_budget_again_and_starts_tasks_once_it_has_room()
    {
        // Tasks 1 and 2 start (1 works, 2 holds a slot); once two have started the usage is at the stop limit, so the
        // budget pause comes before task 3. Task 2 still runs, so the run stays and can resume. Task 1 ends only once
        // task 2 has started: otherwise a slow task 2 lets task 3 take the slot task 1 freed.
        Interlocked.Exchange(ref _failures, 1);
        _twoStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new List<string>();
        _usageOf = () => { lock (started) { return started.Count >= 2 ? _usage : null; } };
        _usage = 95;
        var run = Run(release, started);
        await Wait.UntilAsync(() => _state.CurrentPause() is not null, "the budget pause");
        Assert.DoesNotContain("3", started);

        // A person resumes, but the budget is still used up: the run pauses again and starts nothing.
        Assert.True(_state.Resume());
        await Wait.UntilAsync(() => _events.OfKind(PoolRunEvent.PauseBudget).Count >= 2 && _state.CurrentPause() is not null, "the second budget pause");
        Assert.DoesNotContain("3", started);

        _usage = 10;
        Assert.True(_state.Resume());
        await Wait.UntilAsync(() => { lock (started) { return started.Contains("3"); } }, "task 3 to start once the budget has room");
        Assert.True(HasEvent(PoolRunEvent.Resume));

        release.SetResult();
        await Wait.ForAsync(run, "the run to end");
    }

    // ---------- #663 ----------

    [Fact]
    public void A_waiting_task_names_a_timed_pause_and_its_resume_time()
    {
        var pause = new PoolPause("The Claude service is overloaded. Try again later.", _clock.GetUtcNow().AddMinutes(30), _clock.GetUtcNow());
        var wait = PoolWaiting.Classify("3", "ready", null, new PoolSlot("3", "waiting", "all 2 slot(s) are busy", _clock.GetUtcNow()), pause, false, null, TimeZoneInfo.Utc);

        Assert.Equal(PoolWaitCodes.Paused, wait.Code);
        Assert.Equal(PoolWaitGroup.Pool, wait.Group);
        Assert.Equal("Paused: The Claude service is overloaded. Try again later · resumes at 18:30", wait.Text);
    }

    [Theory]
    [InlineData(PoolStateStore.PersonPauseReason)]
    [InlineData(PoolStateStore.PersonPauseNowReason)]
    public void A_waiting_task_says_until_you_resume_for_a_pause_a_person_ends(string reason)
    {
        var wait = PoolWaiting.Classify("3", "ready", null, null, new PoolPause(reason, null, _clock.GetUtcNow()), false);

        Assert.Equal($"Paused: {reason} · until you resume", wait.Text);
    }

    [Theory]
    [InlineData(Evals.UsageLimit.Reason)]
    [InlineData("Budget: 40 agent runs in 24 hours are used up.")]
    public void A_waiting_task_names_a_usage_limit_and_a_budget_pause(string reason)
    {
        var at = _clock.GetUtcNow().AddHours(2);
        var wait = PoolWaiting.Classify("3", "ready", null, null, new PoolPause(reason, at, _clock.GetUtcNow()), false, null, TimeZoneInfo.Utc);

        Assert.StartsWith("Paused: ", wait.Text, StringComparison.Ordinal);
        Assert.EndsWith("· resumes at 20:00", wait.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("slot", wait.Text, StringComparison.Ordinal);
    }

    private PoolPause Kind(string kind)
    {
        var now = _clock.GetUtcNow();
        return kind switch
        {
            "person" => new PoolPause(PoolStateStore.PersonPauseReason, null, now),
            "person-now" => new PoolPause(PoolStateStore.PersonPauseNowReason, null, now),
            "infrastructure" => new PoolPause("The Claude service is overloaded. Try again later.", now.AddMinutes(30), now),
            "usage-limit" => new PoolPause(Evals.UsageLimit.Reason, now.AddHours(2), now),
            _ => new PoolPause(PoolRunner.BudgetPausePrefix + ", resets at 20:00. 40 agent runs in 24 hours are used up.", now.AddHours(1), now),
        };
    }

    public static TheoryData<string> PauseKinds => new() { "person", "person-now", "infrastructure", "usage-limit", "budget" };

    [Theory]
    [MemberData(nameof(PauseKinds))]
    public void A_waiting_slot_that_says_busy_is_classified_as_paused_with_the_exact_text(string kind)
    {
        var pause = Kind(kind);
        var wait = PoolWaiting.Classify("3", "ready", null, new PoolSlot("3", "waiting", "all 4 slot(s) are busy", _clock.GetUtcNow()), pause, false, null, TimeZoneInfo.Utc);

        Assert.Equal(PoolWaitCodes.Paused, wait.Code);
        Assert.Equal(PoolWaitGroup.Pool, wait.Group);
        Assert.Equal(PoolWaiting.PauseText(pause, TimeZoneInfo.Utc), wait.Text);
        Assert.StartsWith("Paused: ", wait.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_run_paused_for_infrastructure_leaves_the_waiting_slots_with_the_pause_text()
    {
        var (run, release, _) = await PausedRunAsync();
        var text = PoolWaiting.PauseText(_state.CurrentPause()!, _clock.LocalTimeZone);

        await Wait.UntilAsync(() => _state.Slots().Any(s => s.WorkItemId == "3" && s.State == "waiting" && s.Detail == text), "task 3 to say it is paused");
        Assert.DoesNotContain(_state.Slots(), s => s.State == "waiting" && (s.Detail ?? string.Empty).Contains("slot(s) are busy", StringComparison.Ordinal));

        for (var i = 0; i < 5; i++)
        {
            await PoolTurnsAsync(3);
            Assert.Equal(text, _state.Slots().Single(s => s.WorkItemId == "3").Detail);
        }

        release.SetResult();
        await Wait.ForAsync(run, "the run to end");
    }

    [Theory]
    [InlineData("person")]
    [InlineData("budget")]
    public async Task A_pause_while_a_task_runs_replaces_the_busy_text_of_waiting_slots(string kind)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var config = new PoolConfig { Unattended = true, Concurrency = 1 };
        var run = new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            async (id, ct) =>
            {
                if (id == "1")
                {
                    await release.Task.WaitAsync(ct);
                }

                return new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id);
            },
            new PoolRunOptions
            {
                Config = () => Read(config),
                Tasks = Tasks(),
                State = _state,
                Events = _events,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        await Wait.UntilAsync(() => _state.Slots().Any(s => s.WorkItemId == "2" && (s.Detail ?? string.Empty).Contains("slot(s) are busy", StringComparison.Ordinal)), "task 2 to wait for a slot");

        var pause = Kind(kind);
        if (kind == "person")
        {
            _state.PauseByPerson(_clock.GetUtcNow());
        }
        else
        {
            _state.Pause(pause.Reason, pause.RetryAt, pause.CreatedAt);
        }

        var text = PoolWaiting.PauseText(_state.CurrentPause()!, _clock.LocalTimeZone);
        await Wait.UntilAsync(() => new[] { "2", "3" }.All(id => _state.Slots().Any(s => s.WorkItemId == id && s.State == "waiting" && s.Detail == text)), "waiting tasks to say they are paused");
        Assert.DoesNotContain(_state.Slots(), s => s.State == "waiting" && (s.Detail ?? string.Empty).Contains("slot(s) are busy", StringComparison.Ordinal));

        // Several turns of the pool later the pause text is still the stored detail, never the "takes no new tasks" text.
        for (var i = 0; i < 5; i++)
        {
            await PoolTurnsAsync(3);
            foreach (var id in new[] { "2", "3" })
            {
                Assert.Equal(text, _state.Slots().Single(s => s.WorkItemId == id).Detail);
            }
        }

        _state.Resume();
        release.SetResult();
        await Wait.ForAsync(run, "the run to end");
    }

    [Theory]
    [MemberData(nameof(PauseKinds))]
    public void The_self_check_names_the_pause_as_the_reason_for_idle_slots(string kind)
    {
        var pause = Kind(kind);
        _state.Pause(pause.Reason, pause.RetryAt, pause.CreatedAt);
        if (kind.StartsWith("person", StringComparison.Ordinal))
        {
            _state.PauseByPerson(_clock.GetUtcNow(), kind == "person-now");
        }

        _state.SetSlot("3", "waiting", "all 2 slot(s) are busy", _clock.GetUtcNow());
        var config = new PoolConfig { Concurrency = 2, Master = new PoolMasterConfig { AnswerHumanQuestions = true } };
        var check = new PoolSelfCheck(_state, _events, _pool, () => config, _clock);

        Assert.Null(check.Tick("run-1"));
        _clock.Advance(TimeSpan.FromMinutes(config.SelfCheckMinutes));
        var detail = check.Tick("run-1")!.Line;
        Assert.Contains("paused: ", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("reason not known", detail, StringComparison.Ordinal);
    }
}
