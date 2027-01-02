using Autopilot.Core.Local;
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
/// Task 746: a dependent waits while its root may still be fixed (retries, the re-check), is parked only when the root
/// is left for a person, and then with its grandchildren, the code and the root. Tasks 1 -> 2 -> 3 (3 depends on 2, 2 on 1).
/// </summary>
public sealed class DependencyCascadeTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeMaster _master = new();
    private readonly FakeTasks _tasks = new();
    private readonly List<string> _log = [];
    private PoolConfig _config = new() { Unattended = true, Concurrency = 2, Master = new PoolMasterConfig { AnswerHumanQuestions = true } };

    public DependencyCascadeTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
        _tasks.Infos["2"] = new PoolTaskInfo("Two", string.Empty, ["src/2/**"], ["1"]);
        _tasks.Infos["3"] = new PoolTaskInfo("Three", string.Empty, ["src/3/**"], ["2"]);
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

    private Task<PoolRunResult> RunAsync(Func<string, ImplementResult> implement) =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            async (id, _) =>
            {
                lock (_log) { _log.Add("start " + id); }
                await Task.Yield();
                var result = implement(id);
                lock (_log) { _log.Add("end " + id); }
                return result;
            },
            new PoolRunOptions
            {
                Config = () => _config,
                Master = _master,
                Tasks = _tasks,
                State = _state,
                Events = _eventStore ?? new PoolRunEventStore(_workspace, "demo"),
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
                Wait = (_, _) => Task.CompletedTask,
                Jitter = () => 0,
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None).NotCrashedAsync();

    private PoolRunEventStore? _eventStore;

    private sealed class CountingEvents(Ws workspace) : PoolRunEventStore(workspace, "demo")
    {
        public int MergeReads;

        public override IReadOnlyDictionary<string, DateTimeOffset> LatestMerges()
        {
            Interlocked.Increment(ref MergeReads);
            return base.LatestMerges();
        }
    }

    private IEnumerable<string> Started => _log.Where(l => l.StartsWith("start ", StringComparison.Ordinal)).Select(l => l[6..]);

    private ParkedTask ParkedRow(string id) => Assert.Single(_state.Parked(), p => p.WorkItemId == id);

    private void AssertParkedBehind(string id, string root)
    {
        var row = ParkedRow(id);
        Assert.Equal(ParkCodes.Name(ParkCode.DependencyParked), row.Code);
        Assert.Equal(root, ParkCodes.DependencyOf(row.Reason));
    }

    // ---------- the grandchild gap ----------

    [Fact]
    public async Task A_grandchild_never_starts_without_its_parent_and_is_parked_with_the_root()
    {
        // No Autopilot mode: nothing puts a parked task back, so the root's failure goes to a person at once.
        _config = new PoolConfig { Unattended = false, Concurrency = 2 };
        _pool.Add("1");
        _pool.Add("2");
        _pool.Add("3");

        var result = await RunAsync(id => Result(id, ImplementOutcome.Rejected, "gate said no"));

        Assert.Equal(["1"], Started);
        Assert.Single(result.Rejected);
        AssertParkedBehind("2", "1");
        AssertParkedBehind("3", "1");
    }

    [Fact]
    public async Task A_rejected_task_is_parked_for_a_person_with_the_reason_of_its_REJECTED_md()
    {
        _config = new PoolConfig { Unattended = false, Concurrency = 2 };
        _pool.Add("1");
        _pool.Add("2");
        var folder = Path.Combine(_temp, "run-1");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "REJECTED.md"),
            "# Rejected: 1 One\n\nThe reviewer's finding is still open and the fix round did not change the branch, so a person decides.\n\n## Findings\n\n- [x] other\n");

        await RunAsync(id => Result(id, ImplementOutcome.Rejected, "gate said no") with { Location = folder });

        var row = ParkedRow("1");
        Assert.Equal(ParkCodes.Name(ParkCode.Rejected), row.Code);
        Assert.StartsWith("The reviewer's finding is still open", row.Reason);
        Assert.DoesNotContain("Findings", row.Reason);
        AssertParkedBehind("2", "1");
    }

    [Fact]
    public async Task A_dependent_parked_and_unparked_during_the_run_gets_its_waiting_row_again()
    {
        // Issue 712: 2 waits for 1 (row "waiting"), 1 fails and 2 is parked (row cleared). A person answers 1, adds it again and
        // unparks 2: its wait text is the same as before the park, and it still needs a row.
        _config = new PoolConfig { Unattended = false, Concurrency = 3 };
        _pool.Add("1");
        _pool.Add("2");
        _pool.Add("9");
        var firstRun = true;
        var rowBack = false;

        await RunAsync(id =>
        {
            if (id == "9")
            {
                WaitUntil(() => _state.Parked().Any(p => p.WorkItemId == "2"));
                _state.Unpark("1");
                _pool.Add("1");
                // Unpark 2 only once 1 runs again: before that, 1 still counts as rejected in this run, and the pool
                // may park 2 behind it again before it starts 1 (a race that made this test fail under load, issue 796).
                WaitUntil(() => { lock (_log) { return _log.Count(l => l == "start 1") == 2; } });
                _state.Unpark("2");
                _pool.Add("2");
                return Result(id, ImplementOutcome.Published);
            }

            if (firstRun)
            {
                firstRun = false;
                WaitUntil(() => _state.Slots().Any(s => s.WorkItemId == "2" && s.State == "waiting" && s.Detail!.Contains("task 1", StringComparison.Ordinal)));
                return Result(id, ImplementOutcome.Rejected, "gate said no");
            }

            if (id == "1")
            {
                rowBack = WaitUntil(() => _state.Slots().Any(s => s.WorkItemId == "2" && s.State == "waiting" && s.Detail!.Contains("task 1", StringComparison.Ordinal)));
            }

            return Result(id, ImplementOutcome.Published);
        });

        Assert.True(rowBack);
    }

    private string[] _dependsOfTwo = ["1"];

    private void DescribeTwoLive() =>
        _tasks.Describe = (id, _) => Task.FromResult<PoolTaskInfo?>(id == "2"
            ? new PoolTaskInfo("Two", string.Empty, ["src/2/**"], _dependsOfTwo)
            : new PoolTaskInfo("Task " + id, string.Empty, ["src/" + id + "/**"], id == "3" && _dependsOfTwo.Contains("3") ? ["1"] : []));

    [Fact]
    public async Task A_depends_on_label_added_while_the_pool_runs_keeps_the_task_waiting()
    {
        // Issue 1173: 2 waits for 1; while 1 runs, 2 gets depends-on:3, and 3 is still queued behind 1.
        _config = new PoolConfig { Unattended = true, Concurrency = 1, Master = new PoolMasterConfig { AnswerHumanQuestions = true } };
        DescribeTwoLive();
        _pool.Add("1");
        _pool.Add("2");
        _pool.Add("3");

        await RunAsync(id =>
        {
            if (id == "1")
            {
                _dependsOfTwo = ["1", "3"];
            }

            return Result(id, ImplementOutcome.Published);
        });

        Assert.Equal(["start 1", "end 1", "start 3", "end 3", "start 2", "end 2"], _log);
    }

    [Fact]
    public async Task A_depends_on_label_added_while_the_pool_runs_for_a_task_parked_for_a_person_parks_the_task_with_that_root()
    {
        // 2 waits for 1; while 1 runs, 2 gets depends-on:3, and 3 is parked for a person. Not a dependency cycle.
        _config = new PoolConfig { Unattended = false, Concurrency = 2 };
        DescribeTwoLive();
        _state.Park("3", null, "It failed 2 time(s) and the retries are used up: the tests are red.", _clock.GetUtcNow().AddHours(-1), ParkCode.RetriesUsedUp);
        _pool.Add("1");
        _pool.Add("2");

        await RunAsync(id =>
        {
            _dependsOfTwo = ["1", "3"];
            return Result(id, ImplementOutcome.Published);
        });

        Assert.Equal(["1"], Started);
        AssertParkedBehind("2", "3");
        Assert.DoesNotContain("dependency cycle", ParkedRow("2").Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_dependency_added_to_the_pool_after_the_pending_list_was_read_holds_its_dependent()
    {
        // 2 waits for 1. Right before 2 would start, its labels are read again: it now depends on 3, which was added to the pool
        // only after the pass read the queue. 3 is not merged, so 2 starts after it.
        _config = new PoolConfig { Unattended = false, Concurrency = 2 };
        var reads = 0;
        var added = false;
        _tasks.Describe = (id, _) =>
        {
            // Only the scheduling loop's reads count: the first one fills its cache, the second one is the read right before the start.
            // The background triage reads task 2 too, and must not move the moment 3 is added.
            var byTriage = Environment.StackTrace.Contains("Triage", StringComparison.Ordinal);
            if (id == "2" && !added && !byTriage && ++reads == 2)
            {
                added = true;
                _pool.Add("3");
            }

            if (id == "2" && added)
            {
                return Task.FromResult<PoolTaskInfo?>(new PoolTaskInfo("Two", string.Empty, ["src/2/**"], ["1", "3"]));
            }

            return Task.FromResult<PoolTaskInfo?>(id == "2"
                ? new PoolTaskInfo("Two", string.Empty, ["src/2/**"], ["1"])
                : new PoolTaskInfo("Task " + id, string.Empty, ["src/" + id + "/**"], []));
        };
        _pool.Add("1");
        _pool.Add("2");

        await RunAsync(id => Result(id, ImplementOutcome.Published));

        Assert.True(_log.IndexOf("end 3") < _log.IndexOf("start 2"), string.Join(", ", _log));
    }

    [Fact]
    public async Task A_depends_on_label_removed_while_the_pool_runs_no_longer_holds_the_task()
    {
        // 2 waits for 1 and 3; 3 runs until 2 has started. Without a fresh read 2 would wait for 3 for ever.
        _dependsOfTwo = ["1", "3"];
        DescribeTwoLive();
        _pool.Add("1");
        _pool.Add("2");
        _pool.Add("3");

        await RunAsync(id =>
        {
            if (id == "1")
            {
                _dependsOfTwo = ["1"];
            }

            if (id == "3")
            {
                // A waiting task is read again on a 30 s timer: move the clock past it while 3 runs.
                _clock.Advance(TimeSpan.FromSeconds(31));
                WaitUntil(() => { lock (_log) { return _log.Contains("start 2"); } });
            }

            return Result(id, ImplementOutcome.Published);
        });

        Assert.True(_log.IndexOf("start 2") < _log.IndexOf("end 3"));
    }

    private static bool WaitUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(30); // generous: a loaded computer can delay the pool's writes
        while (!condition())
        {
            if (DateTime.UtcNow > until)
            {
                return false;
            }

            Thread.Sleep(20); // pause-allowed: polls a row the running pool writes from another thread
        }

        return true;
    }

    [Fact]
    public async Task A_dependency_parked_in_an_earlier_run_does_not_count_as_done()
    {
        _config = new PoolConfig { Unattended = false, Concurrency = 2 };
        _state.Park("1", null, "It failed 2 time(s) and the retries are used up: the tests are red.", _clock.GetUtcNow().AddHours(-2), ParkCode.RetriesUsedUp);
        _state.Park("2", null, ParkTexts.DependencyFailed("1", null), _clock.GetUtcNow().AddHours(-1), ParkCode.DependencyParked);
        _pool.Add("3");

        await RunAsync(id => Result(id, ImplementOutcome.Published));

        Assert.Empty(Started);
        AssertParkedBehind("3", "1");
    }

    [Fact]
    public async Task A_dependency_that_merged_after_it_was_parked_is_done_and_loses_its_parked_entry()
    {
        // Issue 1168: 1 is left for a person, 2 was parked behind it, then 2 lost its dependency and was added again.
        // 2 merges; 3 (depends on 2) must run, and the old entry of 2 must be gone.
        _config = new PoolConfig { Unattended = false, Concurrency = 1 };
        _tasks.Infos["2"] = new PoolTaskInfo("Two", string.Empty, ["src/2/**"], []);
        _tasks.Integrate = _ => new IntegrationResult(true, "Merged.");
        _state.Park("1", null, "A test assertion changed.", _clock.GetUtcNow().AddHours(-2), ParkCode.AssertionChanges);
        _state.Park("2", null, ParkTexts.DependencyFailed("1", null), _clock.GetUtcNow().AddHours(-1), ParkCode.DependencyParked);
        _pool.Add("2");
        _pool.Add("3");

        await RunAsync(id => Result(id, ImplementOutcome.Published));

        Assert.Equal(["2", "3"], Started);
        Assert.DoesNotContain(_state.Parked(), p => p.WorkItemId is "2" or "3");
    }

    [Fact]
    public async Task A_dependency_published_after_it_was_parked_holds_its_dependent_in_the_next_run_until_it_is_merged()
    {
        // No integration branch: 2 is published and its pull request is open. The next run must not take the publish for a merge.
        _config = new PoolConfig { Unattended = false, Concurrency = 1 };
        _tasks.Infos["2"] = new PoolTaskInfo("Two", string.Empty, ["src/2/**"], []);
        _tasks.UnmergedBranches.Add("autopilot/2");
        _state.Park("1", null, "A test assertion changed.", _clock.GetUtcNow().AddHours(-2), ParkCode.AssertionChanges);
        _state.Park("2", null, ParkTexts.DependencyFailed("1", null), _clock.GetUtcNow().AddHours(-1), ParkCode.DependencyParked);
        _pool.Add("2");

        await RunAsync(id => Result(id, ImplementOutcome.Published));

        Assert.DoesNotContain(_state.Parked(), p => p.WorkItemId == "2");

        _clock.Advance(TimeSpan.FromMinutes(1));
        _pool.Add("3");
        await RunAsync(id => Result(id, ImplementOutcome.Published));

        Assert.Equal(["2"], Started);
        Assert.Equal(["3"], _pool.List().Select(e => e.WorkItemId));

        _tasks.UnmergedBranches.Clear();
        await RunAsync(id => Result(id, ImplementOutcome.Published));

        Assert.Equal(["2", "3"], Started);
    }

    // A workspace of an earlier version: task 2 has a parked entry and was merged or published after it.
    private void StaleParkOfTwo()
    {
        _tasks.Infos["2"] = new PoolTaskInfo("Two", string.Empty, ["src/2/**"], []);
        _state.Park("2", null, "It failed 2 time(s) and the retries are used up: the tests are red.", _clock.GetUtcNow().AddHours(-2), ParkCode.RetriesUsedUp);
        new PoolRunEventStore(_workspace, "demo").Append("earlier-run", PoolRunEvent.TaskMerged, _clock.GetUtcNow().AddHours(-1), "2");
    }

    [Fact]
    public async Task A_stale_parked_entry_of_a_published_dependency_does_not_hide_its_open_branch()
    {
        _config = new PoolConfig { Unattended = false, Concurrency = 1 };
        StaleParkOfTwo();
        _tasks.UnmergedBranches.Add("autopilot/2");
        _pool.Add("3");

        await RunAsync(id => Result(id, ImplementOutcome.Published));

        Assert.Empty(Started);
        Assert.Equal(["3"], _pool.List().Select(e => e.WorkItemId));

        _tasks.UnmergedBranches.Clear();
        await RunAsync(id => Result(id, ImplementOutcome.Published));

        Assert.Equal(["3"], Started);
    }

    [Fact]
    public async Task A_dependency_merged_in_this_run_and_then_left_for_a_person_is_not_done()
    {
        _config = new PoolConfig { Unattended = false, Concurrency = 1 };
        _tasks.Infos["2"] = new PoolTaskInfo("Two", string.Empty, ["src/2/**"], []);
        _tasks.Integrate = _ => new IntegrationResult(true, "Merged.");
        _pool.Add("2");
        _pool.Add("4");

        await RunAsync(id =>
        {
            if (id == "4")
            {
                _pool.Add("2");
                _pool.Add("3");
            }

            var again = id == "2" && Started.Count(s => s == "2") == 2;
            return Result(id, again ? ImplementOutcome.NotReady : ImplementOutcome.Published);
        });

        Assert.Equal(["2", "4", "2"], Started);
        AssertParkedBehind("3", "2");
    }

    [Fact]
    public async Task A_dependency_with_a_stale_parked_entry_that_is_left_for_a_person_in_this_run_is_not_done()
    {
        _config = new PoolConfig { Unattended = false, Concurrency = 1 };
        StaleParkOfTwo();
        _pool.Add("2");
        _pool.Add("3");

        await RunAsync(id => Result(id, ImplementOutcome.NotReady));

        Assert.Equal(["2"], Started);
        AssertParkedBehind("3", "2");
    }

    [Fact]
    public async Task A_closed_dependency_with_a_stale_parked_record_is_done_and_the_dependent_runs()
    {
        _config = new PoolConfig { Unattended = false, Concurrency = 2 };
        _state.Park("1", null, "It failed 2 time(s) and the retries are used up: the tests are red.", _clock.GetUtcNow().AddHours(-2), ParkCode.RetriesUsedUp);
        _tasks.Gone.Add("1");
        _pool.Add("2");

        var result = await RunAsync(id => Result(id, ImplementOutcome.Published));

        Assert.Equal(["2"], Started);
        Assert.Equal(["2"], result.Done.Select(d => d.WorkItemId));
        Assert.Empty(_state.Parked());
    }

    [Fact]
    public async Task A_root_rejected_in_this_run_and_then_closed_is_done_and_its_dependents_run()
    {
        // Issue #723: a person merged the rejected root by hand and closed it; the dependents must not stay parked.
        _config = new PoolConfig { Unattended = false, Concurrency = 2 };
        _pool.Add("1");
        _pool.Add("4");
        _pool.Add("2");
        _pool.Add("3");
        var release = new TaskCompletionSource();
        var run = Task.Run(() => RunAsync(id =>
        {
            if (id == "4")
            {
                release.Task.Wait();
                return Result(id, ImplementOutcome.Published);
            }

            return id == "1" ? Result(id, ImplementOutcome.Rejected, "gate said no") : Result(id, ImplementOutcome.Published);
        }));

        await Wait.UntilAsync(() => _state.Parked().Count(p => ParkCodes.CodeOf(p) == ParkCode.DependencyParked) == 2, "tasks 2 and 3 to be parked behind task 1");
        // The pool writes the parked row first and takes the task out of the queue after it. Added back before that, the
        // task was taken out again and never ran (issue 799): wait until the pool is done with both.
        await Wait.UntilAsync(() => !_pool.List().Any(e => e.WorkItemId is "2" or "3"), "tasks 2 and 3 to leave the queue");
        AssertParkedBehind("2", "1");
        AssertParkedBehind("3", "1");

        // The person merged task 1 by hand and closed it; pool unpark puts the dependents back.
        _tasks.Gone.Add("1");
        foreach (var id in new[] { "2", "3" })
        {
            Assert.True(_state.Unpark(id));
            _pool.Add(id);
        }

        release.SetResult();
        var result = await run;

        Assert.Equal(["2", "3"], result.Done.Select(d => d.WorkItemId).Where(i => i != "4").Order());
        Assert.Contains("2", Started);
        Assert.Contains("3", Started);
        Assert.Empty(_state.Parked());
    }

    [Fact]
    public async Task A_closed_task_parked_behind_a_closed_root_does_not_park_its_dependent()
    {
        _config = new PoolConfig { Unattended = false, Concurrency = 2 };
        _state.Park("1", null, "It failed 2 time(s) and the retries are used up: the tests are red.", _clock.GetUtcNow().AddHours(-2), ParkCode.RetriesUsedUp);
        _state.Park("2", null, ParkTexts.DependencyFailed("1", null), _clock.GetUtcNow().AddHours(-1), ParkCode.DependencyParked);
        _tasks.Gone.UnionWith(["1", "2"]);
        _pool.Add("3");

        await RunAsync(id => Result(id, ImplementOutcome.Published));

        Assert.Equal(["3"], Started);
        Assert.Empty(_state.Parked());
    }

    [Fact]
    public async Task Stale_parked_and_queue_records_of_closed_tasks_are_dropped_when_the_pool_reads_its_state()
    {
        _config = new PoolConfig { Unattended = false, Concurrency = 2 };
        _state.Park("7", null, "It failed.", _clock.GetUtcNow().AddHours(-2), ParkCode.RetriesUsedUp);
        _state.Park("8", null, "It failed.", _clock.GetUtcNow().AddHours(-2), ParkCode.RetriesUsedUp);
        _tasks.Gone.Add("7");
        _pool.Add("7");
        _pool.Add("4");

        await RunAsync(id => Result(id, ImplementOutcome.Published));

        Assert.Equal(["4"], Started);
        Assert.Equal(["8"], _state.Parked().Select(p => p.WorkItemId));
        Assert.Empty(_pool.List());
    }

    // ---------- the root may still be fixed ----------

    [Fact]
    public async Task A_root_fixed_by_a_retry_parks_nothing_and_its_dependents_run_after_it()
    {
        _pool.Add("1");
        _pool.Add("2");
        _pool.Add("3");
        var failedOnce = false;

        var result = await RunAsync(id =>
        {
            if (id == "1" && !failedOnce)
            {
                failedOnce = true;
                return Result(id, ImplementOutcome.Failed, "the tests are red");
            }

            return Result(id, ImplementOutcome.Published);
        });

        Assert.Empty(_state.Parked());
        Assert.Equal(["1", "2", "3"], result.Done.Select(d => d.WorkItemId));
        Assert.Equal(["start 1", "end 1", "start 1", "end 1", "start 2", "end 2", "start 3", "end 3"], _log);
    }

    [Fact]
    public async Task While_the_re_check_may_put_the_root_back_its_dependents_wait_and_are_not_parked()
    {
        // A held lock: the re-check puts the root back after a while; until then the dependents wait in the queue.
        _state.Park("1", null, "Interrupted: a file or folder of the task is in use by another process (index.lock).", _clock.GetUtcNow().AddHours(-1), ParkCode.TransientLock);
        _pool.Add("2");
        _pool.Add("3");

        var result = await RunAsync(id => Result(id, ImplementOutcome.Published));

        Assert.Empty(_state.Parked());
        Assert.Equal(["1", "2", "3"], result.Done.Select(d => d.WorkItemId));
        Assert.DoesNotContain(_state.Decisions(), d => d.WorkItemId is "2" or "3");
    }

    [Fact]
    public async Task Dependents_of_a_root_that_waits_for_the_re_check_stay_queued_when_the_run_ends()
    {
        // Parked a minute ago for a held lock: the re-check waits half an hour before it tries again.
        _state.Park("1", null, "Interrupted: a file or folder of the task is in use by another process (index.lock).", _clock.GetUtcNow().AddMinutes(-1), ParkCode.TransientLock);
        _pool.Add("2");
        _pool.Add("3");

        var result = await RunAsync(id => Result(id, ImplementOutcome.Published));

        Assert.Empty(Started);
        Assert.Equal("1", Assert.Single(_state.Parked()).WorkItemId);
        Assert.Equal(["2", "3"], _pool.List().Select(e => e.WorkItemId).Order(StringComparer.Ordinal));
        Assert.Contains(result.NotReached, n => n.StartsWith("2:", StringComparison.Ordinal) && n.Contains("task 1", StringComparison.Ordinal));
    }

    // ---------- the root is left for a person ----------

    [Fact]
    public async Task A_root_left_for_a_person_parks_its_dependents_and_grandchildren_with_the_root()
    {
        _pool.Add("1");
        _pool.Add("2");
        _pool.Add("3");
        _config = _config with { OnFailure = new PoolFailureConfig { Retries = 0 } };
        // The master's review of the used-up root says a person should look, so the root stays for a person.
        _master.Review = _ => new ParkReview(ParkVerdicts.Person, null, null, string.Empty, "A person should look.");
        _tasks.Evidence["1"] = new ParkEvidence([], [], [], false);

        await RunAsync(id => Result(id, ImplementOutcome.Failed, "the tests are red"));

        Assert.Equal(["1"], Started);
        Assert.Equal(ParkCode.StaysForYou, ParkCodes.CodeOf(ParkedRow("1")));
        AssertParkedBehind("2", "1");
        AssertParkedBehind("3", "1");
    }

    [Fact]
    public async Task When_the_root_merges_the_dependents_come_back_without_the_master_or_the_daily_cap()
    {
        _state.Park("2", null, ParkTexts.DependencyFailed("1", null), _clock.GetUtcNow().AddHours(-1), ParkCode.DependencyParked);
        _state.Park("3", null, ParkTexts.DependencyFailed("1", "2"), _clock.GetUtcNow().AddHours(-1), ParkCode.DependencyParked);
        // Task 3 was already put back twice today for another reason.
        for (var i = 0; i < PoolParkedRecheck.MaxPutBacksPerDay; i++)
        {
            _state.AddDecision("3", DecisionKinds.PutBack, "earlier", PoolParkedRecheck.TransientAnswer, "earlier", null, _clock.GetUtcNow().AddMinutes(-30 + i));
        }

        // The master's decision window is full: a put-back by code is no decision and still happens (task 747).
        var full = new PoolDecisionLimit(() => new PoolMasterConfig { MaxDecisions = 0 }, _state, _clock);
        var made = await new PoolParkedRecheck(_state, _pool, _tasks, () => _config, _clock, _master)
            .RunAsync((id, _) => id == "1", (_, _) => null, full, CancellationToken.None);

        Assert.Equal(["2", "3"], made.Select(d => d.WorkItemId).Order(StringComparer.Ordinal));
        Assert.Empty(_state.Parked());
        Assert.Empty(_state.MasterDecisionsSince(DateTimeOffset.MinValue));
        Assert.Empty(_master.Reviewed);
        Assert.Empty(_master.Asked);
        Assert.Equal(["2", "3"], _pool.List().Select(e => e.WorkItemId).Order(StringComparer.Ordinal));
    }

    // ---------- a tracker project (ADR 0166): the label is on the local copy, read through the same wiring the CLI uses ----------

    // Tracker items 1 and 2; the copy of 2 carries depends-on:1. Like the CLI, no local tasks are given, only the copies.
    private void UseTrackerItems()
    {
        var copies = new Autopilot.Core.Tasks.LocalTaskService(_workspace, "demo");
        copies.Import(new Autopilot.Core.Tasks.TaskImport("1", "One", "Text.", [], false));
        var second = copies.Import(new Autopilot.Core.Tasks.TaskImport("2", "Two", "Text.", [], false)).Task;
        copies.ChangeLabels(second.Number, ["depends-on:1"], null);
        var real = new PipelinePoolTasks(null!, new TrackerItems("1", "2"), new TriageStore(Path.Combine(_temp, "project")), null, null!, new AutopilotConfig(), null, _state, copies: copies);
        _tasks.Describe = real.DescribeAsync;
    }

    [Fact]
    public async Task A_tracker_task_waits_for_its_depends_on_root_with_free_slots_and_status_says_why()
    {
        UseTrackerItems();
        _pool.Add("1");
        _pool.Add("2");
        var release = new TaskCompletionSource();
        var run = Task.Run(() => RunAsync(id => { release.Task.Wait(); return Result(id, ImplementOutcome.Published); }));

        await Wait.UntilAsync(() => Started.Contains("1") && _state.Slots().Any(s => s.WorkItemId == "2" && s.State == "waiting"), "task 1 to start and task 2 to get a waiting slot");
        Assert.Equal(["1"], Started);
        Assert.Contains(_state.Slots(), s => s.WorkItemId == "2" && s.State == "waiting" && s.Detail == "waits for task 1 (depends-on)");
        release.SetResult();
        await run;

        Assert.Equal(["start 1", "end 1", "start 2", "end 2"], _log);
    }

    [Fact]
    public async Task A_tracker_task_is_parked_with_its_root_when_the_root_is_left_for_a_person()
    {
        UseTrackerItems();
        _config = new PoolConfig { Unattended = false, Concurrency = 2 };
        _pool.Add("1");
        _pool.Add("2");

        await RunAsync(id => Result(id, ImplementOutcome.Rejected, "gate said no"));

        Assert.Equal(["1"], Started);
        AssertParkedBehind("2", "1");
    }

    private sealed class TrackerItems(params string[] ids) : IWorkItemSource
    {
        private WorkItem[] Items => [.. ids.Select(id => new WorkItem(id, "Item " + id, "Text.", []))];

        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WorkItem>>(Items);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult(Items.FirstOrDefault(i => i.Id == id));

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public async Task A_dependent_of_a_published_but_unmerged_task_waits_for_the_merge_and_starts_when_it_is_merged()
    {
        // Issue 726: no integration merge (a person merges). Task 2 depends on 1, and 1 is published, not merged.
        // The slots are cleared when a run ends, so an independent task watches the waiting row while the run is going.
        _config = new PoolConfig { Unattended = false, Concurrency = 2 };
        const string Expected = "waits for task 1 (depends-on): it is published and waits to be merged";
        _tasks.UnmergedBranches.Add("autopilot/1");
        _pool.Add("1");
        _pool.Add("2");
        _pool.Add("3");
        _pool.Add("9");
        var rowSeen = false;

        var result = await RunAsync(id =>
        {
            if (id == "9")
            {
                rowSeen = WaitUntil(() => _state.Slots().Any(s => s.WorkItemId == "2" && s.State == "waiting" && s.Detail == Expected));
            }

            return Result(id, ImplementOutcome.Published);
        });

        Assert.True(rowSeen);
        Assert.DoesNotContain("2", Started);
        Assert.DoesNotContain("3", Started);
        Assert.Equal(["1", "9"], result.Done.Select(d => d.WorkItemId).Order(StringComparer.Ordinal));
        Assert.Empty(_state.Parked());
        Assert.Equal(["2", "3"], _pool.List().Select(e => e.WorkItemId).Order(StringComparer.Ordinal));

        // A new run (the pool's memory of this run is gone) while task 1 is still unmerged: the repository says so, 2 still waits.
        _pool.Add("8");
        rowSeen = false;
        await RunAsync(id =>
        {
            if (id == "8")
            {
                rowSeen = WaitUntil(() => _state.Slots().Any(s => s.WorkItemId == "2" && s.State == "waiting" && s.Detail == Expected));
            }

            return Result(id, ImplementOutcome.Published);
        });

        Assert.True(rowSeen);
        Assert.DoesNotContain("2", Started);

        // The person merges task 1: the dependents start in the next run.
        _tasks.UnmergedBranches.Clear();
        await RunAsync(id => Result(id, ImplementOutcome.Published));

        Assert.Contains("2", Started);
        Assert.Contains("3", Started);
    }

    [Fact]
    public async Task An_answer_undone_while_its_task_runs_stays_parked_and_an_older_entry_is_removed_when_the_run_is_published()
    {
        _config = new PoolConfig { Unattended = false, Concurrency = 2 };
        _tasks.Infos["1"] = new PoolTaskInfo("One", string.Empty, ["src/1/**"], []);
        _tasks.Infos["7"] = new PoolTaskInfo("Seven", string.Empty, ["src/7/**"], []);
        _state.Park("7", null, "parked before the run", _clock.GetUtcNow().AddHours(-1), ParkCode.AssertionChanges);
        _pool.Add("1");
        _pool.Add("7");

        await RunAsync(id =>
        {
            if (id == "1")
            {
                _clock.Advance(TimeSpan.FromMinutes(1));
                _state.Park("1", null, "The answer given in Autopilot mode was undone; a person answers this question", _clock.GetUtcNow(), ParkCode.AnswerUndone);
            }

            return Result(id, ImplementOutcome.Published);
        });

        Assert.Contains(_state.Parked(), p => p.WorkItemId == "1");
        Assert.DoesNotContain(_state.Parked(), p => p.WorkItemId == "7");
    }

    [Fact]
    public async Task The_merge_events_are_read_once_in_a_pass_even_with_a_parked_chain()
    {
        _config = new PoolConfig { Unattended = false, Concurrency = 2 };
        var events = new CountingEvents(_workspace);
        _eventStore = events;
        _tasks.Infos["4"] = new PoolTaskInfo("Four", string.Empty, ["src/4/**"], ["2"]);
        _state.Park("1", null, "A test assertion changed.", _clock.GetUtcNow().AddHours(-2), ParkCode.AssertionChanges);
        _state.Park("2", null, ParkTexts.DependencyFailed("1", null), _clock.GetUtcNow().AddHours(-1), ParkCode.DependencyParked);
        _pool.Add("3");
        _pool.Add("4");

        await RunAsync(id => Result(id, ImplementOutcome.Published));

        Assert.Empty(Started);
        Assert.Equal(1, events.MergeReads);
    }

    [Fact]
    public async Task A_dependent_of_a_task_parked_behind_a_published_task_waits_and_is_not_parked_as_a_cycle()
    {
        _config = new PoolConfig { Unattended = false, Concurrency = 1 };
        _tasks.Infos["1"] = new PoolTaskInfo("One", string.Empty, ["src/1/**"], []);
        _tasks.UnmergedBranches.Add("autopilot/1");
        _state.Park("2", null, ParkTexts.DependencyFailed("1", null), _clock.GetUtcNow().AddHours(-1), ParkCode.DependencyParked);
        _pool.Add("1");
        _pool.Add("3");

        await RunAsync(id => Result(id, ImplementOutcome.Published));

        Assert.Equal(["1"], Started);
        Assert.DoesNotContain(_state.Parked(), p => p.WorkItemId == "3");
        Assert.Equal(["3"], _pool.List().Select(e => e.WorkItemId));
    }

    [Fact]
    public async Task A_chain_behind_a_published_task_is_no_cycle_in_two_runs_in_a_row()
    {
        // 1 is published, not merged, and not in the pool; 2 is parked behind it; 3 depends on 2. Each run starts with empty memory.
        _config = new PoolConfig { Unattended = false, Concurrency = 1 };
        _tasks.UnmergedBranches.Add("autopilot/1");
        _state.Park("2", null, ParkTexts.DependencyFailed("1", null), _clock.GetUtcNow().AddHours(-1), ParkCode.DependencyParked);
        _pool.Add("3");

        for (var run = 0; run < 2; run++)
        {
            await RunAsync(id => Result(id, ImplementOutcome.Published));

            Assert.Empty(Started);
            Assert.Equal(["3"], _pool.List().Select(e => e.WorkItemId));
            Assert.DoesNotContain(_state.Parked(), p => p.WorkItemId == "3");
            Assert.DoesNotContain(_state.Parked(), p => p.Reason.Contains("dependency cycle", StringComparison.Ordinal));
            _clock.Advance(TimeSpan.FromMinutes(1));
        }
    }

    [Fact]
    public async Task The_grandchild_does_not_start_before_its_parent_is_merged()
    {
        _pool.Add("2");
        _pool.Add("3");

        var result = await RunAsync(id => Result(id, ImplementOutcome.Published));

        Assert.Equal(["2", "3"], result.Done.Select(d => d.WorkItemId));
        Assert.Equal(["start 2", "end 2", "start 3", "end 3"], _log);
    }
}
