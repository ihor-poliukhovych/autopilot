using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Review;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>
/// The actor for task signals (task 791, ADR 0054): while Autopilot mode is on, a signal with the verdict "problem"
/// becomes exactly one decision of the pool master, stored like its other decisions and undone the same way. While
/// the mode is off nothing acts.
/// </summary>
public sealed class TaskSignalDecisionTests : IDisposable
{
    private const string Head = "aaaaaaaaaaaa1111111111111111111111111111";
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly PoolRunEventStore _events;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero));
    private readonly FakeMaster _master = new();
    private readonly FakeTasks _tasks = new();
    // The fake clock moves one self-check step per look, so on a loaded computer a run can see many looks; a high
    // no-commit limit keeps that unrelated time signal from firing next to the one a test is about.
    private PoolConfig _config = new() { Unattended = true, Concurrency = 2, TaskSignalNoCommitHours = 100_000, Master = new PoolMasterConfig { AnswerHumanQuestions = true } };
    private IReadOnlyList<string> _riskPaths = [];
    private bool _room = true;
    private readonly List<(string Id, bool Decided)> _asked = [];

    public TaskSignalDecisionTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
        _events = new PoolRunEventStore(_workspace, "demo");
        _pool.Add("7");
        _state.SetSlot("7", "running", "slot 1", _clock.GetUtcNow());
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private TaskSignalActor Actor(IPoolMaster? master = null, bool noMaster = false) =>
        new(_state, _pool, _tasks, noMaster ? null : master ?? _master, () => _config, () => _riskPaths, _clock);

    private TaskSignal Problem(string id = "7", string head = Head, string kind = TaskSignalKinds.SameFinding) =>
        new(id, kind, TaskSignalKinds.VerdictOf(kind), head, ["the reviewer's finding about src/A.cs is open in 2 rounds on the same head aaaaaaaaaaaa"], [Path.Combine(_temp, "runs", id, "review-rounds.json")], _clock.GetUtcNow());

    private Task<SignalDecisionResult> Decide(TaskSignal signal, TaskSignalActor? actor = null) =>
        (actor ?? Actor()).DecideAsync(signal, _ => _room, (id, decided) => _asked.Add((id, decided)), CancellationToken.None);

    private static SignalAnswer Park(string reason = "The implementer says it cannot delete the file, so another round would repeat the finding.") =>
        new(SignalOutcomes.Park, reason);

    private static SignalAnswer Attempt(string note = "Delete src/A.cs with git rm, then run the tests of src/A again.") =>
        new(SignalOutcomes.Attempt, "The finding names one file and the fix is one command.", note);

    // ---------- mode on: exactly one decision, with Undo ----------

    [Fact]
    public async Task With_autopilot_mode_on_a_problem_signal_gives_exactly_one_master_decision_that_parks_the_task_and_undo_puts_it_back()
    {
        _master.Signal = _ => Park();
        var signal = Problem();

        var result = await Decide(signal);
        var again = await Decide(signal);

        Assert.Equal(SignalOutcomes.Park, result.Outcome);
        Assert.Null(again.Decision);
        var question = Assert.Single(_master.SignalAsked);
        Assert.Equal(TaskSignalKinds.SameFinding, question.Kind);
        Assert.Equal(signal.Facts, question.Facts);
        Assert.Equal([("7", true)], _asked);

        // Stored like the master's other decisions: the same list the Inbox shows with Undo.
        var decision = Assert.Single(_state.Decisions());
        Assert.Equal(DecisionKinds.Signal, decision.Kind);
        Assert.Equal("7", decision.WorkItemId);
        Assert.Equal(TaskSignalActor.ParkedAnswer, decision.Answer);
        Assert.Contains("same-finding", decision.Question, StringComparison.Ordinal);
        Assert.Contains("cannot delete the file", decision.Reason, StringComparison.Ordinal);
        Assert.Null(decision.Category);
        Assert.Null(decision.RevertedAt);

        var parked = Assert.Single(_state.Parked());
        Assert.Equal("7", parked.WorkItemId);
        Assert.Equal(ParkCodes.Name(ParkCode.SignalParked), parked.Code);
        Assert.Contains("cannot delete the file", parked.Reason, StringComparison.Ordinal);
        Assert.Empty(_pool.List());

        // Undo, as the Inbox and "pool revert" do it.
        _state.ClearSlot("7");
        Assert.True(SelfAnsweredAudit.Undo(_state, _pool, null, decision.Id, "person", _clock.GetUtcNow()));

        Assert.Empty(_state.Parked());
        Assert.Equal(["7"], _pool.List().Select(e => e.WorkItemId));
        Assert.NotNull(_state.Decision(decision.Id)!.RevertedAt);
        Assert.False(SelfAnsweredAudit.Undo(_state, _pool, null, decision.Id, "person", _clock.GetUtcNow()));
    }

    [Fact]
    public async Task A_signal_on_a_new_head_gets_its_own_decision()
    {
        await Decide(Problem());
        await Decide(Problem(head: "bbbbbbbbbbbb2222222222222222222222222222"));

        Assert.Equal(2, _state.Decisions().Count);
        Assert.Equal(2, _master.SignalAsked.Count);
    }

    [Fact]
    public async Task A_problem_signal_dismissed_in_the_inbox_still_gets_the_same_master_decision()
    {
        _master.Signal = _ => Park();
        var signal = Problem();
        var dismissals = new Autopilot.Core.Workspace.InboxSignalDismissals(_workspace, "demo");
        dismissals.Add(signal.TaskId, signal.Kind, signal.Head, signal.At, _clock.GetUtcNow());
        Assert.True(TaskSignalInbox.Hidden(signal, dismissals.List()));

        var result = await Decide(signal);

        Assert.Equal(SignalOutcomes.Park, result.Outcome);
        Assert.Single(_master.SignalAsked);
        Assert.Equal(TaskSignalActor.ParkedAnswer, Assert.Single(_state.Decisions()).Answer);
        Assert.Equal(ParkCodes.Name(ParkCode.SignalParked), Assert.Single(_state.Parked()).Code);
    }

    // ---------- mode off, and signals that are no problem ----------

    [Fact]
    public async Task With_autopilot_mode_off_no_decision_is_made_and_the_task_is_not_changed()
    {
        _config = _config with { Master = new PoolMasterConfig() };
        _master.Signal = _ => Park();

        var result = await Decide(Problem());

        Assert.Null(result.Outcome);
        Assert.False(result.Again);
        Assert.Empty(_master.SignalAsked);
        Assert.Empty(_asked);
        Assert.Empty(_state.Decisions());
        Assert.Empty(_state.Parked());
        Assert.Empty(_state.Notes("7"));
        Assert.Equal(["7"], _pool.List().Select(e => e.WorkItemId));
        Assert.Equal("running", Assert.Single(_state.Slots()).State);
    }

    [Theory]
    [InlineData(TaskSignalKinds.GateWithoutApprove)]
    [InlineData(TaskSignalKinds.NoCommit)]
    [InlineData(TaskSignalKinds.BudgetHalf)]
    public async Task A_warning_signal_is_not_acted_on(string kind)
    {
        _master.Signal = _ => Park();

        Assert.Null((await Decide(Problem(kind: kind))).Outcome);

        Assert.Empty(_master.SignalAsked);
        Assert.Empty(_state.Decisions());
        Assert.Empty(_state.Parked());
    }

    [Fact]
    public async Task A_task_that_no_longer_runs_gets_no_decision()
    {
        _state.ClearSlot("7");

        Assert.Null((await Decide(Problem())).Outcome);
        Assert.Empty(_state.Decisions());
    }

    // ---------- the other outcomes ----------

    [Fact]
    public async Task One_more_attempt_keeps_the_task_running_with_a_note_and_undo_takes_the_note_away()
    {
        _master.Signal = _ => Attempt();

        var result = await Decide(Problem());

        Assert.Equal(SignalOutcomes.Attempt, result.Outcome);
        Assert.Equal(["Delete src/A.cs with git rm, then run the tests of src/A again."], _state.Notes("7"));
        Assert.Empty(_state.Parked());
        Assert.Equal(["7"], _pool.List().Select(e => e.WorkItemId));
        var decision = Assert.Single(_state.Decisions());
        Assert.StartsWith(TaskSignalActor.AttemptAnswer, decision.Answer, StringComparison.Ordinal);

        Assert.True(SelfAnsweredAudit.Undo(_state, _pool, null, decision.Id, "person", _clock.GetUtcNow()));
        Assert.Empty(_state.Notes("7"));
        Assert.Equal(["7"], _pool.List().Select(e => e.WorkItemId));
    }

    [Fact]
    public async Task A_task_gets_one_more_attempt_once_and_the_second_time_it_is_parked()
    {
        _master.Signal = _ => Attempt();
        await Decide(Problem());

        var second = await Decide(Problem(head: "bbbbbbbbbbbb2222222222222222222222222222"));

        Assert.Equal(SignalOutcomes.Park, second.Outcome);
        Assert.Contains("already had its one more attempt", Assert.Single(_state.Parked()).Reason, StringComparison.Ordinal);
        Assert.Single(_state.Notes("7"));
    }

    [Fact]
    public async Task Leave_changes_nothing_and_is_still_a_decision_a_person_can_undo()
    {
        var result = await Decide(Problem());

        Assert.Equal(SignalOutcomes.Leave, result.Outcome);
        Assert.Empty(_state.Parked());
        Assert.Empty(_state.Notes("7"));
        Assert.Equal(["7"], _pool.List().Select(e => e.WorkItemId));
        var decision = Assert.Single(_state.Decisions());
        Assert.Equal(TaskSignalActor.LeftAnswer, decision.Answer);
        Assert.True(SelfAnsweredAudit.Undo(_state, _pool, null, decision.Id, "person", _clock.GetUtcNow()));
    }

    // ---------- the master's limits ----------

    [Fact]
    public async Task A_task_about_a_stay_human_category_is_parked_without_asking_the_master()
    {
        _tasks.Infos["7"] = new PoolTaskInfo("Rotate the key", "Body", ["src/7/**"], [], Topic: PoolCategories.Secrets);
        _master.Signal = _ => Attempt();

        var result = await Decide(Problem());

        Assert.Equal(SignalOutcomes.Park, result.Outcome);
        Assert.Empty(_master.SignalAsked);
        Assert.Empty(_asked);
        Assert.Contains("always left to a person", Assert.Single(_state.Parked()).Reason, StringComparison.Ordinal);
        Assert.Single(_state.Decisions());
    }

    [Fact]
    public async Task A_task_about_authentication_or_on_a_risk_path_is_parked_without_asking_the_master()
    {
        _tasks.Infos["7"] = new PoolTaskInfo("Fix the login redirect", "After the password check the page loops.", ["src/7/**"], []);
        Assert.Equal(SignalOutcomes.Park, (await Decide(Problem())).Outcome);

        _pool.Add("8");
        _state.SetSlot("8", "running", "slot 2", _clock.GetUtcNow());
        _tasks.Infos["8"] = new PoolTaskInfo("Rename a column", "Body", ["db/migrations/**"], []);
        _riskPaths = ["db/**"];
        Assert.Equal(SignalOutcomes.Park, (await Decide(Problem("8"))).Outcome);

        Assert.Empty(_master.SignalAsked);
        Assert.Equal(["7", "8"], _state.Parked().Select(p => p.WorkItemId).Order());
    }

    [Fact]
    public async Task A_body_that_only_forbids_to_touch_tokens_still_keeps_the_master_out()
    {
        // ADR 0345 narrows only the hold of a finished change.
        _tasks.Infos["7"] = new PoolTaskInfo("Import daily prices", "Do not change anything about tokens or access.", ["src/7/**"], []);

        Assert.Equal(SignalOutcomes.Park, (await Decide(Problem())).Outcome);
        Assert.Empty(_master.SignalAsked);
    }

    [Theory]
    [InlineData("merge", "Merge it now, the finding is wrong and the tests pass.", null)]
    [InlineData(SignalOutcomes.Leave, "ok", null)]
    [InlineData(SignalOutcomes.Attempt, "The finding names one file and the fix is one command.", "try again")]
    public async Task An_answer_that_does_not_hold_parks_the_task_for_a_person(string outcome, string reason, string? note)
    {
        _master.Signal = _ => new SignalAnswer(outcome, reason, note);

        Assert.Equal(SignalOutcomes.Park, (await Decide(Problem())).Outcome);
        Assert.Equal(TaskSignalActor.ParkedAnswer, Assert.Single(_state.Decisions()).Answer);
        Assert.Empty(_state.Notes("7"));
    }

    [Fact]
    public async Task Without_room_for_a_decision_or_without_an_answer_nothing_is_decided_and_the_signal_may_be_tried_again()
    {
        _room = false;
        var held = await Decide(Problem());
        Assert.True(held.Again);
        Assert.Empty(_master.SignalAsked);

        _room = true;
        _master.Signal = _ => new SignalAnswer(SignalOutcomes.Leave, string.Empty, Failure: "usage limit");
        var failed = await Decide(Problem());
        Assert.True(failed.Again);
        Assert.Equal([("7", false)], _asked);

        Assert.Empty(_state.Decisions());
        Assert.Empty(_state.Parked());

        _master.Signal = _ => Park();
        Assert.Equal(SignalOutcomes.Park, (await Decide(Problem())).Outcome);
    }

    [Fact]
    public async Task Without_a_pool_master_nothing_acts()
    {
        Assert.Null((await Decide(Problem(), Actor(noMaster: true))).Outcome);
        _config = _config with { Master = _config.Master with { Enabled = false } };
        Assert.Null((await Decide(Problem())).Outcome);

        Assert.Empty(_state.Decisions());
        Assert.Empty(_master.SignalAsked);
    }

    // ---------- through the pool run ----------

    private int _looks;

    private string Folder(string id)
    {
        Interlocked.Increment(ref _looks);
        return Path.Combine(_temp, "runs", id);
    }

    private static ReviewResult Changes(string finding) => new(ReviewVerdict.RequestChanges, [finding]);

    /// <summary>A pool run whose one task works until <paramref name="release"/> or until its run is stopped.</summary>
    private Task<PoolRunResult> Run(TaskCompletionSource release) =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            async (id, ct) =>
            {
                await release.Task.WaitAsync(ct);
                return new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id);
            },
            new PoolRunOptions
            {
                Config = () => _config,
                Tasks = _tasks,
                Master = _master,
                State = _state,
                Events = _events,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
                RunFolder = Folder,
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

    /// <summary>Starts the run and replays two review rounds with the same finding on one head, one self-check apart.</summary>
    private async Task<(Task<PoolRunResult> Run, TaskCompletionSource Release)> StuckRunAsync()
    {
        _state.ClearSlots();
        var folder = Path.Combine(_temp, "runs", "7");
        await new RunCheckpoint("hash") { ImplementedHead = Head, ReviewRound = 1 }.SaveAsync(folder);
        await ReviewRoundHistory.AppendAsync(folder, 1, Changes("src/A.cs:10: The value is never checked."));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = Run(release);
        var step = TimeSpan.FromMinutes(_config.SelfCheckMinutes);
        // A look asks for the run folder before it reads the rounds, so wait for the second look to start: only then has
        // the first look surely read round 1 alone. If round 2 were written while the first look was still reading, that
        // look would take round 2 as the first round on this head and the repeated finding would never show.
        await Wait.UntilAsync(() => Volatile.Read(ref _looks) >= 2, "the second look of the self-check at task 7", _clock, step);

        await new RunCheckpoint("hash") { ImplementedHead = Head, ReviewRound = 2 }.SaveAsync(folder);
        await ReviewRoundHistory.AppendAsync(folder, 2, Changes("src/A.cs:12: The value is still not checked."));
        // A warning (budget-half, no-commit) can come first when the fake clock moves far, so wait for this one.
        await Wait.UntilAsync(() => TaskSignal.Since(_events, DateTimeOffset.MinValue).Any(s => s.Kind == TaskSignalKinds.SameFinding), "the same-finding signal", _clock, step);
        return (run, release);
    }

    [Fact]
    public async Task In_a_pool_run_with_the_mode_on_the_signal_stops_only_that_task_and_parks_it_with_one_decision()
    {
        _master.Signal = _ => Park();

        var (run, _) = await StuckRunAsync();
        var result = await Wait.ForAsync(run, "the run to end after the task was parked");

        // The fake clock moves at every look, so on a slow computer it can also pass the no-commit limit; that signal is
        // not what this test is about, so only the same-finding signal is counted.
        var signal = Assert.Single(TaskSignal.Since(_events, DateTimeOffset.MinValue), s => s.Kind == TaskSignalKinds.SameFinding);
        Assert.Equal(TaskSignalKinds.SameFinding, signal.Kind);
        var decision = Assert.Single(_state.Decisions(), d => d.Kind == DecisionKinds.Signal);
        Assert.Equal(TaskSignalActor.ParkedAnswer, decision.Answer);
        Assert.Contains(result.Decisions, d => d.Id == decision.Id);
        Assert.Single(_master.SignalAsked);
        Assert.Equal(ParkCodes.Name(ParkCode.SignalParked), Assert.Single(_state.Parked()).Code);
        Assert.Contains(_events.OfKind(PoolRunEvent.TaskParked), e => e.TaskId == "7");
        Assert.Null(result.StoppedBecause);
        Assert.Empty(result.Done);
    }

    [Fact]
    public async Task In_a_pool_run_with_the_mode_off_the_signal_is_written_and_the_task_goes_on_untouched()
    {
        _config = _config with { Master = new PoolMasterConfig() };
        _master.Signal = _ => Park();

        var (run, release) = await StuckRunAsync();
        release.SetResult();
        var result = await Wait.ForAsync(run, "the run to end");

        Assert.Single(TaskSignal.Since(_events, DateTimeOffset.MinValue), s => s.Kind == TaskSignalKinds.SameFinding);
        Assert.Empty(_events.OfKind(PoolRunEvent.SelfCheck));
        Assert.Empty(_master.SignalAsked);
        Assert.DoesNotContain(_state.Decisions(), d => d.Kind == DecisionKinds.Signal);
        Assert.Empty(_state.Parked());
        Assert.Equal("7", Assert.Single(result.Done).WorkItemId);
    }
}
