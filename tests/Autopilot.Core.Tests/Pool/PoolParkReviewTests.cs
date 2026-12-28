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
/// Autopilot mode works off more parked tasks: used-up retries get one more attempt when the facts allow it, files the
/// agents cannot write are named, and "already done" is verified. The cases are modelled on real parks.
/// </summary>
public sealed class PoolParkReviewTests : IDisposable
{
    private const string UsedUp = "It failed 2 time(s) and the retries are used up: slice 2 of 3 failed: the tests are red.";
    private const string DoneReason = "Triage says the work is already done: Already done: the command exists in src/Cli and has tests.";
    private const string TestName = "App.Tests.UpdateApiTests.Update_starts_while_the_pool_runs";
    private const string Fix = "b31a624cf0aa11112222333344445555666677778";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeMaster _master = new();
    private readonly FakeTasks _tasks = new();
    private IReadOnlyList<string> _risk = [];
    private PoolConfig _config = new() { Unattended = true, Master = new PoolMasterConfig { AnswerHumanQuestions = true } };

    public PoolParkReviewTests()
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

    private Task<IReadOnlyList<PoolDecision>> RecheckAsync(Func<string?, string, string?>? reserve = null) =>
        new PoolParkedRecheck(_state, _pool, _tasks, () => _config, _clock, _master, () => _risk)
            .RunAsync((_, _) => false, (w, k) => reserve?.Invoke(w, k), new PoolDecisionLimit(() => _config.Master, _state, _clock), CancellationToken.None);

    private void Park(string id, string reason)
    {
        _state.Park(id, null, reason, _clock.GetUtcNow().AddHours(-1));
        _state.SetFailures(id, 2, _clock.GetUtcNow());
    }

    private bool InPool(string id) => _pool.List().Any(i => i.WorkItemId == id);

    private string Reason(string id) => Assert.Single(_state.Parked(), p => p.WorkItemId == id).Reason;

    private static ParkEvidence Failed(bool changedByTask = false, int flaky = 0, params FixCommit[] later) =>
        new([new FailedTestFact(TestName, changedByTask, later, flaky)], [], [], false);

    private static ParkReview Says(string verdict, string? commit = null, string? cites = null, string notes = "") =>
        new(verdict, commit, cites, notes, "Because the log says so.");

    // ---------- used-up retries ----------

    [Fact]
    public async Task A_task_whose_base_got_a_fix_gets_one_more_attempt()
    {
        Park("321", UsedUp);
        _tasks.Evidence["321"] = Failed(later: new FixCommit(Fix, "fix(update): wait for the pool"));
        _master.Review = _ => Says(ParkVerdicts.BaseFixed, commit: "b31a624");

        var decision = Assert.Single(await RecheckAsync());

        Assert.Equal(DecisionKinds.PutBack, decision.Kind);
        Assert.Equal(PoolParkedRecheck.ExtraAttemptAnswer, decision.Answer);
        Assert.Contains("b31a624c", decision.Reason);
        Assert.True(InPool("321"));
        Assert.Empty(_state.Parked());
        Assert.Contains("321", _tasks.Retried);
        Assert.Empty(_tasks.Answers);
        // One attempt, not new retries: the count stands where the next failure parks.
        Assert.Equal(_config.OnFailure.Retries, _state.Failures("321"));
        Assert.True(_state.ParkReview("321").ExtraAttemptUsed);
    }

    [Fact]
    public async Task Unstable_tests_give_one_more_attempt()
    {
        Park("321", UsedUp);
        _tasks.Evidence["321"] = Failed(flaky: 3);
        _master.Review = _ => Says(ParkVerdicts.Unstable);

        Assert.Single(await RecheckAsync());
        Assert.True(InPool("321"));
    }

    [Fact]
    public async Task A_real_failure_gets_the_notes_of_the_master_with_the_attempt()
    {
        Park("459", UsedUp);
        _tasks.Evidence["459"] = Failed(changedByTask: true);
        _master.Review = _ => Says(ParkVerdicts.Real, cites: TestName, notes: "Return the default pipeline when none is chosen.");

        Assert.Single(await RecheckAsync());

        var (id, text) = Assert.Single(_tasks.Answers);
        Assert.Equal("459", id);
        Assert.Equal(PoolParkedRecheck.NotePrefix + "Return the default pipeline when none is chosen.", text);
    }

    [Theory]
    // base-fixed without a newer commit, with the task's own test, or with a commit that is not in the list
    [InlineData(ParkVerdicts.BaseFixed, false, 0, false, "b31a624", null, "")]
    [InlineData(ParkVerdicts.BaseFixed, true, 0, true, "b31a624", null, "")]
    [InlineData(ParkVerdicts.BaseFixed, false, 0, true, "0000000", null, "")]
    // unstable with no other flaky run, or with the task's own test
    [InlineData(ParkVerdicts.Unstable, false, 0, false, null, null, "")]
    [InlineData(ParkVerdicts.Unstable, true, 4, false, null, null, "")]
    // real without notes, or citing something that is not there
    [InlineData(ParkVerdicts.Real, true, 0, false, null, TestName, "")]
    [InlineData(ParkVerdicts.Real, true, 0, false, null, "finding 1", "Fix it.")]
    [InlineData(ParkVerdicts.Person, false, 4, false, null, null, "")]
    [InlineData("something else", false, 4, false, null, null, "")]
    public async Task A_verdict_the_facts_do_not_support_leaves_the_task_with_one_line(
        string verdict, bool changedByTask, int flaky, bool hasFix, string? commit, string? cites, string notes)
    {
        Park("459", UsedUp);
        _tasks.Evidence["459"] = Failed(changedByTask, flaky, hasFix ? [new FixCommit(Fix, "fix")] : []);
        _master.Review = _ => Says(verdict, commit, cites, notes);

        Assert.Empty(await RecheckAsync());

        Assert.False(InPool("459"));
        Assert.StartsWith(ParkTexts.StaysPrefix, Reason("459"));
        Assert.Equal(UsedUp, ParkTexts.Original(Reason("459")));
        Assert.Empty(_tasks.Retried);

        // The same park is reviewed once.
        await RecheckAsync();
        Assert.Single(_master.Reviewed);
    }

    [Fact]
    public async Task A_change_on_a_risk_path_stays_without_a_master_run()
    {
        Park("459", UsedUp);
        _tasks.Evidence["459"] = Failed(flaky: 3) with { HighRisk = true };

        Assert.Empty(await RecheckAsync());

        Assert.Empty(_master.Reviewed);
        Assert.Contains("risk path", Reason("459"));
    }

    [Theory]
    [InlineData("It failed 2 time(s) and the retries are used up: the test sets password=Hunter2Hunter2x9.", null)]
    [InlineData("It failed 2 time(s) and the retries are used up: tests are red.", PoolCategories.Secrets)]
    [InlineData("The pool master did not decide: it failed and the retries are used up.", null)]
    public async Task What_a_person_must_decide_is_never_reviewed(string reason, string? category)
    {
        _state.Park("576", category, reason, _clock.GetUtcNow());
        _tasks.Evidence["576"] = Failed(flaky: 3);
        _master.Review = _ => Says(ParkVerdicts.Unstable);

        Assert.Empty(await RecheckAsync());
        Assert.Empty(_master.Reviewed);
        Assert.Equal(reason, Reason("576"));
    }

    [Fact]
    public async Task There_is_no_second_extra_attempt_also_after_a_restart_and_on_a_later_day()
    {
        Park("321", UsedUp);
        _tasks.Evidence["321"] = Failed(flaky: 3);
        _master.Review = _ => Says(ParkVerdicts.Unstable);
        Assert.Single(await RecheckAsync());

        _pool.Remove("321");
        _clock.Advance(TimeSpan.FromDays(2));
        Park("321", "It failed 2 time(s) and the retries are used up: red again.");
        // A new store and a new re-check, as after a restart.
        var again = await new PoolParkedRecheck(new PoolStateStore(_workspace, "demo"), _pool, _tasks, () => _config, _clock, _master)
            .RunAsync((_, _) => true, (_, _) => null, new PoolDecisionLimit(() => _config.Master, _state, _clock), CancellationToken.None);

        Assert.Empty(again);
        Assert.False(InPool("321"));
        Assert.Single(_master.Reviewed);

        // A person puts it back: it may get one again.
        Assert.True(_state.Unpark("321"));
        Park("321", UsedUp);
        Assert.Single(await RecheckAsync());
    }

    [Fact]
    public async Task A_master_that_cannot_run_reviews_nothing_and_is_asked_again()
    {
        Park("321", UsedUp);
        _tasks.Evidence["321"] = Failed(flaky: 3);
        _master.Review = _ => new ParkReview(ParkVerdicts.Person, null, null, string.Empty, "failed", "You've hit your usage limit.");

        Assert.Empty(await RecheckAsync());
        Assert.Equal(UsedUp, Reason("321"));

        _master.Review = _ => Says(ParkVerdicts.Unstable);
        Assert.Single(await RecheckAsync());
    }

    [Fact]
    public async Task The_budget_stops_the_review()
    {
        Park("321", UsedUp);
        _tasks.Evidence["321"] = Failed(flaky: 3);

        Assert.Empty(await RecheckAsync((_, _) => "the budget is used up"));
        Assert.Empty(_master.Reviewed);
        Assert.Equal(UsedUp, Reason("321"));
    }

    [Fact]
    public async Task With_autopilot_mode_off_nothing_is_reviewed()
    {
        _config = _config with { Master = new PoolMasterConfig { AnswerHumanQuestions = false } };
        Park("321", UsedUp);
        Park("335", DoneReason);
        _tasks.Evidence["321"] = Failed(flaky: 3);

        Assert.Empty(await RecheckAsync());
        Assert.Empty(_master.Reviewed);
        Assert.Empty(_master.Verified);
        Assert.Equal(UsedUp, Reason("321"));
    }

    // ---------- Undo ----------

    [Fact]
    public async Task Undo_parks_the_task_again_as_it_stood_and_the_pool_leaves_it()
    {
        Park("459", UsedUp);
        _tasks.Evidence["459"] = Failed(changedByTask: true);
        _master.Review = _ => Says(ParkVerdicts.Real, cites: TestName, notes: "Fix the default.");
        var decision = Assert.Single(await RecheckAsync());
        _state.AddNote("459", PoolParkedRecheck.NotePrefix + "Fix the default.", _clock.GetUtcNow());

        Assert.True(SelfAnsweredAudit.Undo(_state, _pool, null, decision.Id, "person", _clock.GetUtcNow()));

        Assert.False(InPool("459"));
        Assert.Equal(UsedUp, Reason("459"));
        Assert.Equal(2, _state.Failures("459"));
        Assert.Empty(_state.Notes("459"));
        Assert.NotNull(_state.Decision(decision.Id)!.RevertedAt);

        _clock.Advance(TimeSpan.FromDays(2));
        Assert.Empty(await RecheckAsync());
        Assert.Single(_master.Reviewed);
        Assert.False(InPool("459"));
    }

    [Fact]
    public async Task Undo_of_a_put_back_leaves_a_running_task_alone()
    {
        Park("321", UsedUp);
        _tasks.Evidence["321"] = Failed(flaky: 3);
        _master.Review = _ => Says(ParkVerdicts.Unstable);
        var decision = Assert.Single(await RecheckAsync());
        _state.SetSlot("321", "running", null, _clock.GetUtcNow());

        Assert.False(SelfAnsweredAudit.Undo(_state, _pool, null, decision.Id, "person", _clock.GetUtcNow()));

        Assert.True(InPool("321"));
        Assert.Empty(_state.Parked());
        Assert.Null(_state.Decision(decision.Id)!.RevertedAt);
    }

    [Fact]
    public void Undo_of_a_put_back_without_a_record_parks_with_the_reason_in_the_decision()
    {
        _pool.Add("2");
        var decision = _state.AddDecision("2", DecisionKinds.PutBack, SelfAnsweredAudit.ParkedPrefix + "waits for task 1", "Put back.", "task 1 has merged", null, _clock.GetUtcNow());

        Assert.True(SelfAnsweredAudit.Undo(_state, _pool, null, decision.Id, "person", _clock.GetUtcNow()));

        Assert.False(InPool("2"));
        Assert.Equal("waits for task 1", Reason("2"));
    }

    // ---------- files the agents cannot write ----------

    [Fact]
    public async Task Blocked_files_are_said_plainly_and_the_attempt_comes_once_they_can_be_written()
    {
        Park("577", UsedUp);
        _tasks.Evidence["577"] = ParkEvidence.Empty with { Blocked = [new BlockedFile("AGENTS.md"), new BlockedFile("tests/TmpDump.cs", true)] };

        Assert.Empty(await RecheckAsync());

        var reason = Reason("577");
        Assert.StartsWith("Blocked: the agents cannot write AGENTS.md or delete tests/TmpDump.cs.", reason);
        Assert.Equal(UsedUp, ParkTexts.Original(reason));
        Assert.Empty(_master.Reviewed);
        var waiting = PoolWaiting.Classify("577", "parked", _state.Parked()[0], null, null, false);
        Assert.Equal(PoolWaitCodes.BlockedFiles, waiting.Code);
        Assert.Equal(PoolWaitGroup.You, waiting.Group);
        Assert.StartsWith("agents cannot write AGENTS.md", waiting.Text);

        // Again: the text is not stacked.
        await RecheckAsync();
        Assert.Equal(reason, Reason("577"));

        // A person allows the writes: the task gets its attempt without a master run.
        _tasks.Evidence["577"] = ParkEvidence.Empty;
        var decision = Assert.Single(await RecheckAsync());
        Assert.Contains("AGENTS.md", decision.Reason);
        Assert.Empty(_master.Reviewed);
        Assert.True(InPool("577"));
    }

    // ---------- already done ----------

    private void DoneTask(string id, bool allProven)
    {
        _tasks.DoneQuestions[id] = new DoneQuestion(id, "Task " + id, "Body", "Already done.", ["The command prints the version."]);
        _tasks.Prove = (_, _) => new DoneProof(allProven, [allProven ? "Met: the command prints the version." : "Not proven: the command prints the version. (no test)"], "origin/main at 1a2b3c4d");
    }

    [Fact]
    public async Task Already_done_with_every_criterion_proven_is_closed_with_the_evidence_and_listed_as_a_decision()
    {
        Park("335", DoneReason);
        DoneTask("335", true);

        var made = await RecheckAsync();

        Assert.Empty(made);
        Assert.Single(_master.Verified);
        var closed = Assert.Single(_tasks.ClosedDone);
        Assert.Equal("335", closed.Id);
        Assert.Contains("Met: ", closed.Evidence);
        Assert.False(InPool("335"));
        Assert.Empty(_state.Parked());
        var decision = Assert.Single(_state.Decisions(), d => d.Kind == DecisionKinds.AlreadyDone);
        Assert.Equal(AlreadyDoneClose.ClosedAnswer, decision.Answer);
        Assert.Equal(closed.Evidence, decision.Reason);
    }

    [Fact]
    public async Task Already_done_without_proof_is_not_closed_and_the_question_stays()
    {
        Park("335", DoneReason);
        DoneTask("335", false);

        await RecheckAsync();
        await RecheckAsync();

        Assert.Single(_master.Verified);
        Assert.Empty(_tasks.ClosedDone);
        Assert.Empty(_state.Decisions());
        var reason = Reason("335");
        Assert.StartsWith(ParkTexts.AlreadyDonePrefix, reason);
        Assert.Contains("not all of it could be proven", reason);
        Assert.Contains("origin/main at 1a2b3c4d", reason);
        Assert.False(_state.ParkReview("335").DoneProven);
    }

    [Theory]
    [InlineData("person", "src/335/**", "labelled person")]
    [InlineData("security", "src/335/**", "labelled person or security")]
    [InlineData(null, "src/335/**", "risk path")]
    public async Task Already_done_stays_with_a_person_for_a_person_or_security_label_or_a_risk_path(string? label, string path, string says)
    {
        Park("335", DoneReason);
        DoneTask("335", true);
        _risk = ["src/335/**"];
        _tasks.Infos["335"] = new PoolTaskInfo("Task 335", "Body", [path], []) { Labels = label is null ? [] : [label] };

        await RecheckAsync();

        Assert.Empty(_tasks.ClosedDone);
        Assert.Empty(_state.Decisions());
        Assert.Contains(says.Split(' ')[^1], Reason("335"));
        Assert.Contains("every criterion was proven. Read: origin/main at 1a2b3c4d.", Reason("335"));
        Assert.True(_state.ParkReview("335").DoneProven);
    }

    [Fact]
    public async Task Undo_reopens_the_closed_task_and_it_waits_for_a_person_with_the_proof()
    {
        Park("335", DoneReason);
        DoneTask("335", true);
        await RecheckAsync();
        var decision = Assert.Single(_state.Decisions(), d => d.Kind == DecisionKinds.AlreadyDone);

        Assert.True(SelfAnsweredAudit.Undo(_state, _pool, null, decision.Id, "ihor", _clock.GetUtcNow()));

        Assert.NotNull(_state.Decision(decision.Id)!.RevertedAt);
        Assert.False(InPool("335"));
        Assert.Contains("close was undone", Reason("335"));
        Assert.Contains("Met:", Reason("335"));
        Assert.False(SelfAnsweredAudit.Undo(_state, _pool, null, decision.Id, "ihor", _clock.GetUtcNow()));
        // Not checked again, so it is not closed a second time.
        await RecheckAsync();
        Assert.Single(_tasks.ClosedDone);
    }

    [Fact]
    public async Task A_park_an_older_build_wrote_for_already_done_is_verified_too()
    {
        Park("335", "The task is still not ready after the master's answer. Triage says needs-human: Already done: the command exists. Verify then close.");
        DoneTask("335", false);

        await RecheckAsync();

        Assert.Single(_master.Verified);
        Assert.StartsWith(ParkTexts.AlreadyDonePrefix, Reason("335"));
    }

    // ---------- in a pool run ----------

    private Task<PoolRunResult> RunAsync(Func<string, Task<ImplementResult>> implement) =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo", (id, _) => implement(id),
            new PoolRunOptions
            {
                Config = () => _config,
                Master = _master,
                Tasks = _tasks,
                State = _state,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

    [Fact]
    public async Task A_run_reviews_a_new_park_at_once_and_parks_for_good_after_the_one_attempt()
    {
        _pool.Add("321");
        _tasks.Evidence["321"] = Failed(flaky: 3);
        _master.Review = _ => Says(ParkVerdicts.Unstable);
        var calls = 0;

        await RunAsync(id =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new ImplementResult(id, ImplementOutcome.Rejected, "the tests are red", "autopilot/" + id));
        });

        // The first try, the configured retry and the one extra attempt.
        Assert.Equal(2 + _config.OnFailure.Retries - 1 + 1, calls);
        Assert.Single(_master.Reviewed);
        Assert.Contains("retries are used up", Reason("321"));
        Assert.Single(_state.Decisions(), d => d.Kind == DecisionKinds.PutBack);
        Assert.False(InPool("321"));
    }

    [Fact]
    public async Task A_run_names_the_blocked_file_in_the_park_it_writes()
    {
        _pool.Add("577");
        _tasks.Evidence["577"] = ParkEvidence.Empty with { Blocked = [new BlockedFile("AGENTS.md")] };

        await RunAsync(id => Task.FromResult(new ImplementResult(id, ImplementOutcome.Rejected, "the tests are red", "autopilot/" + id)));

        Assert.StartsWith("Blocked: the agents cannot write AGENTS.md.", Reason("577"));
        Assert.Empty(_master.Reviewed);
    }

    [Fact]
    public async Task A_run_parks_an_already_done_task_without_asking_for_an_answer_and_verifies_it()
    {
        _pool.Add("335");
        _tasks.Questions["335"] = "Already done: the command exists.";
        var implemented = 0;
        DoneTask("335", true);
        var asked = new PoolTriage(PoolTriageState.NeedsHuman, "Already done: the command exists.") { AlreadyDone = true };
        _tasks.State["335"] = asked;
        _tasks.Retriage = _ => asked;

        await RunAsync(id =>
        {
            implemented++;
            return Task.FromResult(new ImplementResult(id, ImplementOutcome.NotReady, "needs-human", "autopilot/" + id));
        });

        Assert.Empty(_master.Asked);
        Assert.Empty(_tasks.Answers);
        Assert.Single(_master.Verified);
        Assert.Single(_tasks.ClosedDone);
        Assert.Single(_state.Decisions(), d => d.Kind == DecisionKinds.AlreadyDone);
    }
}
