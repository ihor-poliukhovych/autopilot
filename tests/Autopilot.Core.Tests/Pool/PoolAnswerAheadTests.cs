using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>In Autopilot mode the master answers a question as soon as background triage asks it (task 582).</summary>
public sealed class PoolAnswerAheadTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 11, 30, 1, 0, 0, TimeSpan.Zero));
    private readonly IdleTurns _idle = new();
    private readonly FakeMaster _master = new();
    private readonly FakeTasks _tasks = new();
    private readonly HashSet<string> _answered = [];
    private readonly TaskCompletionSource _implementing = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Func<string, ImplementResult?>? _implement;
    private PoolConfig _config =new() { Unattended = true, Concurrency = 1, Master = new PoolMasterConfig { AnswerHumanQuestions = true } };

    public PoolAnswerAheadTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
        _master.Answer = _ => new MasterAnswer(true, 1, "Option one.", "Easy to undo.", PoolCategories.Other, true);

        // A task in the question list asks until it has an answer; after that triage finds it agent-ready.
        _tasks.Retriage = id =>
        {
            bool answered;
            lock (_tasks.Answers) { answered = _tasks.Answers.Any(a => a.Id == id); }
            return _answered.Contains(id) && !answered
                ? new PoolTriage(PoolTriageState.NeedsHuman, "Which one? Option 1 (recommended) or option 2.")
                : new PoolTriage(PoolTriageState.AgentReady, "Clear.");
        };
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

    // Tasks 1 to 4 are queued, task 1 runs until the gate opens; the given tasks are untriaged and their triage asks a question.
    private (Task<PoolRunResult> Run, TaskCompletionSource Gate) Start(params string[] asking)
    {
        foreach (var id in new[] { "1", "2", "3", "4" })
        {
            _pool.Add(id);
        }

        _tasks.Untriaged.UnionWith(asking);
        _answered.UnionWith(asking);
        var gate = new TaskCompletionSource();
        var run = new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            async (id, _) =>
            {
                if (id == "1")
                {
                    _implementing.TrySetResult();
                    await gate.Task;
                }

                return _implement?.Invoke(id) ?? Done(id);
            },
            new PoolRunOptions
            {
                Config = () => _config,
                Master = _master,
                Tasks = _tasks,
                State = _state,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
                TriageAheadIdle = _idle.Turn,
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);
        return (run, gate);
    }

    private static Task WaitAsync(Func<bool> condition) => Wait.UntilAsync(condition, "the pool to reach the state the test needs");

    // The background triage of a task covers the master's answer too: once the step is idle with no triage running,
    // every ahead answer it was going to give has been given.
    private Task AheadDoneAsync() => _idle.NextAsync((_, running) => running == 0, "the background triages and their answers to end");

    private int Triages(string id)
    {
        lock (_tasks.Triaged) { return _tasks.Triaged.Count(t => t == id); }
    }

    private int Asked(string id)
    {
        lock (_master.Asked) { return _master.Asked.Count(t => t == id); }
    }

    private bool HasAnswer(string id)
    {
        lock (_tasks.Answers) { return _tasks.Answers.Any(a => a.Id == id); }
    }

    [Fact]
    public async Task With_the_mode_on_a_question_far_back_in_the_queue_is_answered_and_retriaged_before_the_pool_reaches_the_task()
    {
        var (run, gate) = Start("4");

        await WaitAsync(() => Triages("4") == 2);

        // Task 1 still runs: the pool has not reached task 4, yet its answer and decision are stored.
        Assert.False(run.IsCompleted);
        Assert.True(HasAnswer("4"));
        Assert.Equal(1, Asked("4"));
        var decision = Assert.Single(_state.Decisions());
        Assert.Equal("4", decision.WorkItemId);
        Assert.Equal(DecisionKinds.Answer, decision.Kind);
        Assert.Equal(PoolTriageState.AgentReady, (await _tasks.TriageStateAsync("4", CancellationToken.None)).State);

        gate.SetResult();
        var result = await run;

        // The task's own run finds it agent-ready: no second question to the master, no second decision.
        Assert.Contains(result.Done, d => d.WorkItemId == "4");
        Assert.Equal(1, Asked("4"));
        Assert.Single(_state.Decisions());
        Assert.Equal(2, Triages("4"));
        Assert.Empty(_state.Parked());
    }

    [Fact]
    public async Task A_task_answered_ahead_that_left_the_pool_is_queued_again_and_built_in_the_same_run()
    {
        var removed = false;
        _tasks.Retriage = id =>
        {
            bool answered;
            lock (_tasks.Answers) { answered = _tasks.Answers.Any(a => a.Id == id); }
            if (id == "4" && answered && !removed)
            {
                // The task leaves the queue while the answer is stored, as in issue 959.
                removed = true;
                _pool.Remove("4");
            }

            return _answered.Contains(id) && !answered
                ? new PoolTriage(PoolTriageState.NeedsHuman, "Which one? Option 1 (recommended) or option 2.")
                : new PoolTriage(PoolTriageState.AgentReady, "Clear.");
        };
        // Task 5 depends on 4: it waits for it and is built after it, not parked as "left for a person".
        _tasks.Infos["5"] = new PoolTaskInfo("Task 5", "Body of 5", ["src/5/**"], ["4"]);
        _pool.Add("5");
        var (run, gate) = Start("4");

        await WaitAsync(() => removed);
        await AheadDoneAsync();
        gate.SetResult();
        var result = await run;

        Assert.Contains(result.Done, d => d.WorkItemId == "4");
        Assert.Contains(result.Done, d => d.WorkItemId == "5");
        Assert.Empty(_state.Parked());
    }

    // The task leaves the queue while the answer is stored; a person's removal is recorded at the given time (null: none).
    private void LeaveWhileAnswered(Func<DateTimeOffset?> personRemovedAt)
    {
        var removed = false;
        _tasks.Retriage = id =>
        {
            bool answered;
            lock (_tasks.Answers) { answered = _tasks.Answers.Any(a => a.Id == id); }
            if (id == "4" && answered && !removed)
            {
                _pool.Remove("4");
                if (personRemovedAt() is { } at)
                {
                    new PushedHeadStore(_workspace, "demo").MarkRemovedByPerson("4", at);
                }

                removed = true;
            }

            return _answered.Contains(id) && !answered
                ? new PoolTriage(PoolTriageState.NeedsHuman, "Which one? Option 1 (recommended) or option 2.")
                : new PoolTriage(PoolTriageState.AgentReady, "Clear.");
        };
    }

    [Fact]
    public async Task A_task_a_person_removed_while_the_master_answered_is_not_queued_again()
    {
        LeaveWhileAnswered(() => _clock.GetUtcNow());
        var (run, gate) = Start("4");

        await WaitAsync(() => HasAnswer("4"));
        await AheadDoneAsync();
        gate.SetResult();
        var result = await run;

        Assert.DoesNotContain(result.Done, d => d.WorkItemId == "4");
        Assert.DoesNotContain(_pool.List(), e => e.WorkItemId == "4");
    }

    [Fact]
    public async Task A_removal_record_older_than_the_answer_does_not_stop_a_lost_task_from_being_queued_again()
    {
        LeaveWhileAnswered(() => _clock.GetUtcNow().AddHours(-1));
        var (run, gate) = Start("4");

        await WaitAsync(() => HasAnswer("4"));
        await AheadDoneAsync();
        gate.SetResult();
        var result = await run;

        Assert.Contains(result.Done, d => d.WorkItemId == "4");
    }

    [Fact]
    public async Task After_pool_add_a_task_removed_before_is_queued_again_when_it_is_lost()
    {
        var store = new PushedHeadStore(_workspace, "demo");
        store.MarkRemovedByPerson("4", _clock.GetUtcNow().AddHours(1));
        store.ClearRemoved("4");
        LeaveWhileAnswered(() => null);
        var (run, gate) = Start("4");

        await WaitAsync(() => HasAnswer("4"));
        await AheadDoneAsync();
        gate.SetResult();
        var result = await run;

        Assert.Contains(result.Done, d => d.WorkItemId == "4");
    }

    [Theory]
    [InlineData(ImplementOutcome.NotFound)]
    [InlineData(ImplementOutcome.NotReady)]
    public async Task A_task_answered_by_the_master_that_ends_not_ready_or_not_found_is_parked_with_a_reason(ImplementOutcome outcome)
    {
        _implement = id => id == "4" ? new ImplementResult(id, outcome, "Work item 4 is gone.") : null;
        var (run, gate) = Start("4");

        await WaitAsync(() => Triages("4") == 2);
        gate.SetResult();
        await run;

        var parked = Assert.Single(_state.Parked());
        Assert.Equal("4", parked.WorkItemId);
        Assert.False(string.IsNullOrWhiteSpace(parked.Reason));
        Assert.False(string.IsNullOrWhiteSpace(parked.Code));
    }

    [Fact]
    public async Task With_the_mode_off_a_background_question_is_not_answered_ahead_and_stays()
    {
        _config = _config with { Master = new PoolMasterConfig { AnswerHumanQuestions = false } };
        var (run, gate) = Start("4");

        await WaitAsync(() => Triages("4") == 1);
        await AheadDoneAsync();

        Assert.False(run.IsCompleted);
        Assert.Equal(0, Asked("4"));
        Assert.False(HasAnswer("4"));
        Assert.Empty(_state.Decisions());
        Assert.Equal(PoolTriageState.NeedsHuman, (await _tasks.TriageStateAsync("4", CancellationToken.None)).State);

        gate.SetResult();
        await run;
    }

    [Theory]
    [InlineData(PoolCategories.Secrets)]
    [InlineData(PoolCategories.Paid)]
    public async Task With_the_mode_on_a_question_in_a_stay_human_category_is_not_answered_ahead(string topic)
    {
        _tasks.Infos["4"] = new PoolTaskInfo("Task 4", "Body", ["src/4/**"], [], Topic: topic);
        var (run, gate) = Start("4");

        await WaitAsync(() => Triages("4") == 1);
        await AheadDoneAsync();

        Assert.Equal(0, Asked("4"));
        Assert.False(HasAnswer("4"));
        Assert.Empty(_state.Decisions());
        Assert.Equal(PoolTriageState.NeedsHuman, (await _tasks.TriageStateAsync("4", CancellationToken.None)).State);

        gate.SetResult();
        await run;
        Assert.Equal(topic, Assert.Single(_state.Parked()).Category);
    }

    [Fact]
    public async Task With_the_mode_on_a_question_that_hits_the_safety_net_is_not_answered_ahead()
    {
        _tasks.Infos["4"] = new PoolTaskInfo("Task 4", "Set the key sk-ant-api03-abcdefghijklmnopqrstuvwxyz0123456789 in the config.", ["src/4/**"], []);
        var (run, gate) = Start("4");

        await WaitAsync(() => Triages("4") == 1);
        await AheadDoneAsync();

        Assert.Equal(0, Asked("4"));
        Assert.False(HasAnswer("4"));

        gate.SetResult();
        await run;
    }

    [Fact]
    public async Task A_used_up_budget_stops_the_ahead_answers_without_pausing_the_pool()
    {
        // Task 1's implement run and task 4's background triage use the two agent runs: the master gets none.
        _config = _config with { Budget = new PoolBudgetConfig { MaxAgentRuns = 2 } };
        _tasks.RetriageHook = _ => _implementing.Task;
        var (run, gate) = Start("4");

        await WaitAsync(() => Triages("4") == 1);
        gate.SetResult();
        await run; // ends only after the background step and its answers have ended

        // With the budget used up the pool stops, so the master is never asked, ahead or later.
        // (The pool's own budget check before the next task may pause it; that is not the ahead path.)
        Assert.Equal(0, Asked("4"));
        Assert.False(HasAnswer("4"));
        Assert.Empty(_state.Decisions());
    }

    [Fact]
    public async Task A_master_that_is_down_stops_the_ahead_answers_without_pausing_the_pool()
    {
        _config = _config with { Triage = new PoolTriageConfig { Concurrency = 1 } };
        _master.Answer = _ => new MasterAnswer(false, null, string.Empty, "The master run failed.", PoolCategories.Other, false,
            "Claude Code reported an error (success, api_error): You've hit your 5-hour limit · resets 7pm (Europe/Warsaw)");
        var (run, gate) = Start("3", "4");

        await WaitAsync(() => Triages("3") >= 1 && Triages("4") >= 1);
        await AheadDoneAsync();

        // One try, then the ahead answers stop; the pool is not paused and task 1 still runs.
        lock (_master.Asked) { Assert.Single(_master.Asked); }
        Assert.Empty(_tasks.Answers);
        Assert.Null(_state.CurrentPause());
        Assert.False(run.IsCompleted);

        gate.SetResult();
        await run;
    }

    [Fact]
    public async Task The_decision_window_also_limits_the_ahead_answers()
    {
        _config = _config with { Master = new PoolMasterConfig { AnswerHumanQuestions = true, MaxDecisions = 1 } };
        _config = _config with { Triage = new PoolTriageConfig { Concurrency = 1 } };
        var (run, gate) = Start("3", "4");

        await WaitAsync(() => Triages("3") >= 1 && Triages("4") >= 1);
        await AheadDoneAsync();

        lock (_master.Asked) { Assert.Single(_master.Asked); }
        Assert.Single(_state.Decisions());
        Assert.Null(_state.CurrentPause());

        gate.SetResult();
        // Task 747: the run holds the other question until the window moves.
        _clock.Advance(TimeSpan.FromHours(7));
        await run;
    }

    [Fact]
    public async Task Ahead_answers_run_one_at_a_time()
    {
        _config = _config with { Triage = new PoolTriageConfig { Concurrency = 3 } };
        int active = 0, most = 0;
        _master.Answer = _ =>
        {
            var now = Interlocked.Increment(ref active);
            int seen;
            while ((seen = Volatile.Read(ref most)) < now && Interlocked.CompareExchange(ref most, now, seen) != seen)
            {
            }

            // Keeps this answer open, so a second one that wrongly started next to it would be counted. The test
            // passes whatever the length is (docs/TESTING.md, "Pauses that remain").
            Thread.Sleep(200); // pause-allowed: slow fake, see above
            Interlocked.Decrement(ref active);
            return new MasterAnswer(true, 1, "Option one.", "Easy to undo.", PoolCategories.Other, true);
        };
        var (run, gate) = Start("2", "3", "4");

        await WaitAsync(() => HasAnswer("2") && HasAnswer("3") && HasAnswer("4"));
        gate.SetResult();
        await run;

        Assert.Equal(1, most);
        Assert.Equal(3, _state.Decisions().Count);
    }
}
