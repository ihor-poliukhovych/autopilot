using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Workspace;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>The four defects of the first unattended runs: topic check, shared paths, dead runs, budget stops.</summary>
public sealed class PoolRobustnessTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 11, 28, 1, 0, 0, TimeSpan.Zero));
    private readonly FakeMaster _master = new();
    private readonly FakeTasks _tasks = new();
    private PoolConfig _config = new() { Unattended = true };
    private int _pid = 1;

    // The free pauses the pool waited (task 745); a test never waits on a sleep.
    private readonly List<TimeSpan> _waits = [];

    public PoolRobustnessTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
        _master.Answer = _ => new MasterAnswer(true, 1, "Option 1.", "It is the recommended one.", PoolCategories.Other, true);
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

    private PoolRunner Runner(Func<string, Task<ImplementResult>> implement, Func<int, bool>? alive = null, TimeSpan? heartbeat = null, Func<double?>? usage = null, AgentRunRecorder? agentRuns = null, Func<Task>? wait = null)
    {
        var isAlive = alive ?? (_ => false);
        return new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, isAlive, () => _pid, _clock), "demo", (id, _) => implement(id),
            new PoolRunOptions
            {
                Config = () => _config,
                Master = _master,
                Tasks = _tasks,
                State = _state,
                TaskLock = new TaskRunLock(_workspace, isAlive, () => _pid, _clock),
                Clock = _clock,
                IsProcessAlive = isAlive,
                UsagePercent = usage,
                CurrentPid = () => _pid,
                PollInterval = TimeSpan.FromMilliseconds(20),
                HeartbeatInterval = heartbeat ?? TimeSpan.FromMilliseconds(20),
                AgentRuns = agentRuns,
                Wait = (pause, _) => { lock (_waits) { _waits.Add(pause); } return wait?.Invoke() ?? Task.CompletedTask; },
                Jitter = () => 0,
            });
    }

    private Task<PoolRunResult> RunAsync(Func<string, Task<ImplementResult>> implement, Func<int, bool>? alive = null) =>
        Runner(implement, alive).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

    private void Add(params string[] ids)
    {
        foreach (var id in ids)
        {
            _pool.Add(id);
        }
    }

    private static Task WaitAsync(Func<bool> condition) => Wait.UntilAsync(condition, "the pool to reach the state the test needs");

    // ---------- 259: the UI's triage lock, and a pool that never crashes ----------

    [Fact]
    public async Task A_task_whose_triage_lock_a_live_process_holds_is_not_triaged_by_the_pool_and_is_parked_naming_the_holder()
    {
        Add("1", "2");
        _tasks.Untriaged.Add("1");
        var ui = new TaskRunLock(_workspace, _ => true, () => 99, _clock);
        using var uiLock = ui.AcquireTriage("demo", "1", "web UI triage");

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)), alive: _ => true);

        Assert.DoesNotContain("1", _tasks.Triaged);
        var parked = Assert.Single(result.Parked);
        Assert.Equal("1", parked.WorkItemId);
        Assert.Contains("web UI triage", parked.Reason, StringComparison.Ordinal);
        Assert.Contains("99", parked.Reason, StringComparison.Ordinal);
        Assert.Equal(["2"], result.Done.Select(d => d.WorkItemId));
    }

    [Fact]
    public async Task A_task_the_UI_is_triaging_that_already_has_a_stored_result_is_implemented_from_that_result()
    {
        Add("1");
        var ui = new TaskRunLock(_workspace, _ => true, () => 99, _clock);
        using var uiLock = ui.AcquireTriage("demo", "1", "web UI triage");

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)), alive: _ => true);

        Assert.Empty(_tasks.Triaged);
        Assert.Empty(result.Parked);
        Assert.Equal("1", Assert.Single(result.Done).WorkItemId);
    }

    [Fact]
    public async Task A_locked_worktree_error_parks_that_task_and_the_pool_goes_on_and_writes_its_report()
    {
        Add("1", "2", "3");
        _tasks.Faults["2"] = new IOException("The process cannot access the file 'C:\\wt\\@triage-2' because it is being used by another process.");

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Equal(["1", "3"], result.Done.Select(d => d.WorkItemId).Order());
        var parked = Assert.Single(result.Parked);
        Assert.Equal("2", parked.WorkItemId);
        Assert.Contains("another process", parked.Reason, StringComparison.Ordinal);
        Assert.True(File.Exists(result.ReportPath));
        Assert.Contains("2:", await File.ReadAllTextAsync(result.ReportPath!), StringComparison.Ordinal);
    }

    // ---------- a held file or git lock (task 745) ----------

    private static IOException HeldFile() =>
        new("The process cannot access the file 'D:/wt/autopilot-2/x.cs' because it is being used by another process.");

    [Fact]
    public async Task A_held_file_twice_then_free_merges_the_task_without_using_a_retry()
    {
        Add("2");
        _tasks.Faults["2"] = HeldFile();
        _tasks.FaultTimes["2"] = 2;

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Equal("2", Assert.Single(result.Done).WorkItemId);
        Assert.Empty(result.Parked);
        Assert.Equal(0, _state.Failures("2"));
        Assert.Equal([TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)], _waits);
    }

    [Fact]
    public async Task A_held_file_three_times_parks_the_task_with_the_transient_code_and_no_retry_used()
    {
        Add("2");
        _tasks.Faults["2"] = HeldFile();
        _tasks.FaultTimes["2"] = 3;
        var implemented = 0;

        var result = await RunAsync(id => { implemented++; return Task.FromResult(Result(id, ImplementOutcome.Published)); });

        Assert.Equal(0, implemented);
        Assert.Single(result.Parked);
        var parked = Assert.Single(_state.Parked());
        Assert.Equal("2", parked.WorkItemId);
        Assert.Equal(ParkCodes.Name(ParkCode.TransientLock), parked.Code);
        Assert.Equal(PoolParkedRecheck.Cause.Infrastructure, PoolParkedRecheck.Classify(parked, [], []));
        Assert.Contains("tried 3 time(s)", parked.Reason, StringComparison.Ordinal);
        Assert.Equal(0, _state.Failures("2"));
        Assert.Equal([TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)], _waits);
    }

    [Fact]
    public async Task A_git_lock_is_tried_again_like_a_held_file()
    {
        Add("2");
        _tasks.Faults["2"] = new InvalidOperationException("fatal: Unable to create 'D:/repo/.git/index.lock': File exists.");
        _tasks.FaultTimes["2"] = 1;

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Equal("2", Assert.Single(result.Done).WorkItemId);
        Assert.Equal([TimeSpan.FromSeconds(30)], _waits);
    }

    [Fact]
    public async Task A_branch_that_cannot_be_kept_is_parked_as_infrastructure_naming_the_branch_and_git_error()
    {
        Add("2");
        _tasks.Faults["2"] = new Autopilot.Core.Git.BranchKeepException("autopilot/2", "autopilot/2-attempt-1", "error: unable to write ref (git said no)");

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Single(result.Parked);
        var parked = Assert.Single(_state.Parked());
        Assert.Equal(PoolParkedRecheck.Cause.Infrastructure, PoolParkedRecheck.Classify(parked, [], []));
        Assert.Contains("autopilot/2", parked.Reason, StringComparison.Ordinal);
        Assert.Contains("git said no", parked.Reason, StringComparison.Ordinal);
        Assert.False(parked.Reason.StartsWith("Interrupted by an unexpected error", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_branch_kept_while_git_holds_a_lock_is_tried_again_after_a_pause()
    {
        Add("2");
        _tasks.Faults["2"] = new Autopilot.Core.Git.BranchKeepException(
            "autopilot/2", "autopilot/2-attempt-1", "fatal: Unable to create '/repo/.git/packed-refs.lock': File exists.");
        _tasks.FaultTimes["2"] = 1;

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Equal("2", Assert.Single(result.Done).WorkItemId);
        Assert.Empty(_state.Parked());
        Assert.Equal([TimeSpan.FromSeconds(30)], _waits);
    }

    [Fact]
    public async Task Another_error_of_a_task_is_still_parked_at_once_without_a_pause()
    {
        Add("2");
        _tasks.Faults["2"] = new InvalidOperationException("Something else broke.");

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        var parked = Assert.Single(result.Parked);
        Assert.Contains("Something else broke.", parked.Reason, StringComparison.Ordinal);
        Assert.Equal(ParkCodes.Name(ParkCode.Interrupted), Assert.Single(_state.Parked()).Code);
        Assert.Empty(_waits);
    }

    [Fact]
    public async Task An_unexpected_exception_in_the_pool_loop_still_writes_the_report()
    {
        Add("1");
        var runner = new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false, () => _pid, _clock), "demo",
            (id, _) => Task.FromResult(Result(id, ImplementOutcome.Published)),
            new PoolRunOptions
            {
                Config = () => throw new InvalidOperationException("config exploded"),
                Unattended = false,
                Clock = _clock,
                CurrentPid = () => _pid,
            });

        var result = await runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        Assert.Contains("config exploded", result.StoppedBecause, StringComparison.Ordinal);
        Assert.False(result.Succeeded);
        Assert.True(File.Exists(result.ReportPath));
    }

    // Task 1199: why the pool process ends is in out/pool.log.
    [Fact]
    public async Task An_unhandled_exception_in_a_slot_task_ends_the_run_with_one_pool_log_line_naming_the_exception_and_the_task()
    {
        Add("7");
        _state.FaultInPark = () => throw new InvalidOperationException("injected park failure");

        var result = await RunAsync(_ => throw new ArgumentException("boom"));

        Assert.Contains("unexpected error", result.StoppedBecause, StringComparison.Ordinal);
        var line = Assert.Single(File.ReadAllLines(_state.PoolLogPath));
        Assert.Contains("crashed: unhandled System.InvalidOperationException: injected park failure", line, StringComparison.Ordinal);
        Assert.Contains("slot task 7", line, StringComparison.Ordinal);
        Assert.Contains("stack:", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_run_that_ends_cleanly_writes_a_stopped_line_with_the_cause_to_the_pool_log()
    {
        Add("7");

        await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        var line = Assert.Single(File.ReadAllLines(_state.PoolLogPath));
        Assert.Contains("stopped: nothing left to do", line, StringComparison.Ordinal);
    }

    // ---------- Windows stopped a child process (task 819) ----------

    private static Autopilot.Core.Git.BranchKeepException HostStoppedBranch(string id) => new(
        "autopilot/" + id, $"autopilot/{id}-attempt-1", $"git branch autopilot/{id}-attempt-1 autopilot/{id} failed (exit code -1073741502): ");

    [Fact]
    public async Task A_git_branch_stopped_by_Windows_once_is_tried_again_without_using_a_retry()
    {
        Add("2");
        _tasks.Faults["2"] = HostStoppedBranch("2");
        _tasks.FaultTimes["2"] = 1;

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Equal("2", Assert.Single(result.Done).WorkItemId);
        Assert.Empty(_state.Parked());
        Assert.Equal(0, _state.Failures("2"));
        Assert.Equal([TimeSpan.FromSeconds(30)], _waits);
    }

    [Fact]
    public async Task A_git_branch_Windows_keeps_stopping_leaves_the_task_queued_and_pauses_the_pool()
    {
        Add("2");
        _tasks.Faults["2"] = HostStoppedBranch("2");

        await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.StartsWith(HostFailures.PauseReason, _state.CurrentPause()!.Reason, StringComparison.Ordinal);
        Assert.Equal([TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)], _waits);
        Assert.Empty(_state.Parked());
        Assert.Equal(0, _state.Failures("2"));
        Assert.Contains(_pool.List(), e => e.WorkItemId == "2");
    }

    [Fact]
    public async Task A_run_that_failed_because_Windows_stopped_it_uses_no_retry()
    {
        Add("2");
        var calls = 0;

        var result = await RunAsync(id => Task.FromResult(++calls == 1
            ? Result(id, ImplementOutcome.Failed, "Claude Code exited with code -1073741510 and no output.")
            : Result(id, ImplementOutcome.Published)));

        Assert.Equal("2", Assert.Single(result.Done).WorkItemId);
        Assert.Equal(0, _state.Failures("2"));
        Assert.Empty(_state.Parked());
    }

    [Fact]
    public async Task Two_slots_stopped_by_Windows_within_a_minute_pause_the_pool_with_a_host_failure_reason()
    {
        _config = _config with { Concurrency = 2 };
        Add("1", "2");
        _tasks.Faults["1"] = HostStoppedBranch("1");
        _tasks.Faults["2"] = HostStoppedBranch("2");

        // A free pause ends only once the pool is paused, so no task can use up its tries alone: only the second
        // slot's failure can pause the pool.
        await Runner(id => Task.FromResult(Result(id, ImplementOutcome.Published)), wait: () => WaitAsync(() => _state.CurrentPause() is not null))
            .RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        var pause = _state.CurrentPause()!;
        Assert.StartsWith("Host failure", pause.Reason, StringComparison.Ordinal);
        Assert.Equal(_clock.GetUtcNow().AddMinutes(5), pause.RetryAt);
        Assert.Empty(_state.Parked());
        Assert.Equal(0, _state.Failures("1") + _state.Failures("2"));
    }

    // ---------- an agent killed from outside (task 1300, ADR 0309) ----------

    private static readonly string OutsideKill = AgentKill.Outside("Claude Code", "State of the machine when it ended: free memory 9000 MB of 16000 MB (MemAvailable).");

    [Fact]
    public async Task An_agent_killed_once_from_outside_is_tried_again_without_a_retry_and_the_other_tasks_go_on()
    {
        _config = _config with { Concurrency = 2 };
        Add("1", "2");
        var killed = 0;

        var result = await RunAsync(id => Task.FromResult(id == "1" && ++killed == 1
            ? Result(id, ImplementOutcome.Failed, "The implementer run failed: " + OutsideKill)
            : Result(id, ImplementOutcome.Published)));

        Assert.Equal(["1", "2"], result.Done.Select(d => d.WorkItemId).Order());
        Assert.Equal(0, _state.Failures("1"));
        Assert.Empty(_state.Parked());
        Assert.Null(_state.CurrentPause());
        Assert.Equal([TimeSpan.FromSeconds(30)], _waits);
    }

    [Fact]
    public async Task A_second_kill_from_outside_directly_after_the_first_pauses_the_pool_names_the_SIGKILL_and_says_nothing_restarts_it()
    {
        Add("2", "3");

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Failed, OutsideKill)));

        var pause = _state.CurrentPause()!;
        Assert.StartsWith(HostFailures.KillPauseReason, pause.Reason, StringComparison.Ordinal);
        Assert.Contains("SIGKILL", pause.Reason, StringComparison.Ordinal);
        Assert.Equal([TimeSpan.FromSeconds(30)], _waits);
        Assert.EndsWith(PoolRunner.NothingRestartsText, result.StoppedBecause, StringComparison.Ordinal);
        Assert.Contains(PoolRunner.NothingRestartsText, File.ReadAllText(result.ReportPath!), StringComparison.Ordinal);
        Assert.Empty(_state.Parked());
        Assert.Equal(0, _state.Failures("2"));
    }

    [Fact]
    public async Task Two_slots_killed_from_outside_within_a_minute_pause_the_pool_naming_the_SIGKILL()
    {
        _config = _config with { Concurrency = 2 };
        Add("1", "2");

        await Runner(id => Task.FromResult(Result(id, ImplementOutcome.Failed, OutsideKill)), wait: () => WaitAsync(() => _state.CurrentPause() is not null))
            .RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        Assert.StartsWith(HostFailures.KillPauseReason, _state.CurrentPause()!.Reason, StringComparison.Ordinal);
        Assert.Empty(_state.Parked());
    }

    // ---------- 229: the topic comes from triage and the master, a narrow safety net stays ----------

    [Fact]
    public async Task The_texts_of_tasks_229_232_and_185_reach_the_master_instead_of_being_parked_for_a_word()
    {
        Add("229", "232", "185");
        _tasks.Infos["229"] = new PoolTaskInfo(
            "Pool master parks a task for the topic 'settings' only because the text mentions a config option",
            "Task 185 (stale local base branch) was parked as 'The question is about settings, which is always left to a person' because the question text mentions a config option. The alwaysAsk check is a keyword match and over-triggers. Make the topic come from the master/triage as a structured field (and only keyword-match as a safety net on a narrow list), show the matched word in the park reason, and add a test with this exact text.",
            ["src/Autopilot.Core/Pool/**", "tests/Autopilot.Core.Tests/**"], [], Topic: PoolCategories.Other, PathSource: PathSource.Triage);
        _tasks.Questions["229"] = "Part of this already exists: the master already returns a structured `category`, and `ParkReason` already checks it. The over-trigger is the keyword pre-check, which scans the whole task text before the master is asked. Narrowing it also loosens the guard for secrets, paid and stored-data, so someone has to decide what the safety net keeps. Which scope do you want? I recommend 1: it fixes the settings false positive and keeps the guard for the high-risk topics.";
        _tasks.Infos["232"] = new PoolTaskInfo(
            "Pool never runs two tasks together: every task shares the project's writable paths",
            "In the first real pool run with concurrency 2 every task waited with 'shares files with task 185' because paths come from the project's writablePaths unless the task text has a Paths: line, so nothing ran in parallel. Triage should output the expected write paths per task (structured field), the pool should use them, and the Pool page should show the overlap in plain words. Until then parallelism is theoretical.",
            ["src/Autopilot.Core/Prompts/**"], [], Topic: null, PathSource: PathSource.Triage);
        _tasks.Questions["232"] = "Should this ship as one change or in steps, and what should the pool do when triage's guessed paths are wrong or missing? The item spans the triage output schema and prompt, the pool scheduler and the Pool web page. Wrong guesses mean two tasks may write the same files, so the fallback needs a decision. I recommend option 1: do the structured field and the pool use first.";
        _tasks.Infos["185"] = new PoolTaskInfo(
            "Triage and implement silently use a stale local base branch",
            "Steps: register a project whose local main is behind origin/main, triage a task about code that exists only on origin/main. Expected: fetch and base on origin/<base> (or at least doctor and the run header warn 'main is N commits behind origin/main'), and show the commit used for the run in the UI.",
            ["src/Autopilot.Core/Git/**"], [], Topic: PoolCategories.Other, PathSource: PathSource.Triage);
        _tasks.Questions["185"] = "Which fix do you want when the local base branch is behind origin: (A) fetch and base runs on origin/<base>, (B) only warn in doctor, the run header and the UI, or (C) warn by default and fetch only when a config option is set? The item allows both A and B, and A adds network access and changes which commit every run uses. I recommend C: it is safe for offline use, local-only branches and users with unpushed local commits, and it still fixes the silent stale base.";

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Equal(["185", "229", "232"], _master.Asked.Order());
        Assert.Equal(["185", "229", "232"], result.Done.Select(d => d.WorkItemId).Order());
        Assert.Empty(result.Parked);
        Assert.Empty(_state.Parked());
        Assert.Equal(3, _state.Decisions().Count);
    }

    [Fact]
    public async Task A_topic_triage_gave_parks_the_task_and_the_reason_names_it()
    {
        Add("1");
        _tasks.Infos["1"] = new PoolTaskInfo("Choose the retention", "Body", ["src/1/**"], [], Topic: PoolCategories.Paid, PathSource: PathSource.Triage);
        _tasks.Questions["1"] = "How long do we keep it?";

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Empty(_master.Asked);
        var parked = Assert.Single(_state.Parked());
        Assert.Equal(PoolCategories.Paid, parked.Category);
        Assert.Contains("Triage says the question is about paid", parked.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_masters_own_topic_parks_the_task_and_the_reason_says_who_said_it()
    {
        Add("1");
        _tasks.Questions["1"] = "Which retention?";
        _master.Answer = _ => new MasterAnswer(true, 1, "30 days.", "Fine.", PoolCategories.Settings, true);

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Equal(["1"], _master.Asked);
        Assert.Contains("The pool master says the question is about settings", Assert.Single(result.Parked).Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Use this key: -----BEGIN RSA PRIVATE KEY----- MIIE...", "a private key block")]
    [InlineData("The token is ghp_abcdefghijklmnopqrstuvwxyz0123456789 for the bot.", "a GitHub token")]
    [InlineData("Set password = Zx81hunter2Qq in the compose file.", "\"password\"")]
    public async Task A_real_secret_value_in_the_text_is_parked_without_asking_the_master(string text, string named)
    {
        Add("1");
        _tasks.Infos["1"] = new PoolTaskInfo("Wire the client", text, ["src/1/**"], [], PathSource: PathSource.Triage);
        _tasks.Questions["1"] = "Which header name?";

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Empty(_master.Asked);
        var parked = Assert.Single(_state.Parked());
        Assert.Equal(PoolCategories.Secrets, parked.Category);
        Assert.Contains(named, parked.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", parked.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_change_to_a_sensitive_path_is_parked_but_the_projects_default_paths_are_not_a_signal()
    {
        Add("1", "2");
        _tasks.Infos["1"] = new PoolTaskInfo("Add a column", "Body", ["src/Db/Migrations/**"], [], PathSource: PathSource.Triage);
        _tasks.Infos["2"] = new PoolTaskInfo("Sort the list", "Body", ["**/.env", "src/**"], [], PathSource: PathSource.Project);
        _tasks.Questions["1"] = "Which type?";
        _tasks.Questions["2"] = "Sort by name or date?";

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Equal(["2"], _master.Asked);
        var parked = Assert.Single(_state.Parked());
        Assert.Equal("1", parked.WorkItemId);
        Assert.Equal(PoolCategories.StoredData, parked.Category);
        Assert.Contains("src/Db/Migrations/**", parked.Reason, StringComparison.Ordinal);
        Assert.Contains("database migrations", parked.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Words_alone_are_no_signal_and_only_categories_in_the_list_count()
    {
        string[] all = [.. PoolCategories.All];
        Assert.Null(MasterGuard.SafetyNet("Show the secrets page, change the password policy and the rules, settings, billing and the config option.", [], all));
        Assert.Null(MasterGuard.SafetyNet("The password is set from the environment.", ["src/**"], all));
        Assert.Null(MasterGuard.SafetyNet("password: required", [], all));
        Assert.NotNull(MasterGuard.SafetyNet("Use AKIAABCDEFGHIJKLMNOP as the key id.", [], all));
        Assert.Null(MasterGuard.SafetyNet("Use AKIAABCDEFGHIJKLMNOP as the key id.", [], [PoolCategories.Paid]));
        Assert.NotNull(MasterGuard.SafetyNet("x", ["config/.env.production"], all));
        Assert.NotNull(MasterGuard.SafetyNet("x", ["deploy/secrets/**"], all));
        Assert.Null(MasterGuard.SafetyNet("x", ["src/**", "docs/**"], all));
        Assert.Null(MasterGuard.SafetyNet("x", ["config/.env.production"], [PoolCategories.Paid]));
    }

    // ---------- 362: the slot says what the running task does ----------

    [Fact]
    public async Task A_running_slot_carries_the_stage_and_attempt_and_keeps_the_total_start()
    {
        Add("1");
        PoolSlot? seen = null;
        var result = await RunAsync(id =>
        {
            seen = _state.Slots().Single();
            return Task.FromResult(Result(id, ImplementOutcome.Published));
        });

        Assert.Single(result.Done);
        Assert.NotNull(seen);
        Assert.Equal("running", seen!.State);
        Assert.Equal(PoolStages.Build, seen.Stage);
        Assert.Equal(1, seen.Attempt);
        Assert.NotNull(seen.StageSince);
        Assert.Equal(_clock.GetUtcNow(), seen.Since);
    }

    [Fact]
    public void Stage_columns_are_optional_old_callers_get_null_and_SetStage_keeps_Since()
    {
        var start = _clock.GetUtcNow();
        _state.SetSlot("7", "running", "slot 1", start);
        var old = Assert.Single(_state.Slots());
        Assert.Null(old.Stage);
        Assert.Null(old.Attempt);
        Assert.Null(old.StageSince);

        _state.SetStage("7", PoolStages.Review(2), 1, start.AddMinutes(13));
        var now = Assert.Single(_state.Slots());
        Assert.Equal("review round 2", now.Stage);
        Assert.Equal(1, now.Attempt);
        Assert.Equal(start.AddMinutes(13), now.StageSince);
        Assert.Equal(start, now.Since);

        _state.SetSlot("8", "running", null, start, "gate", 2, start.AddMinutes(1));
        Assert.Equal("gate", _state.Slots().Single(s => s.WorkItemId == "8").Stage);
    }

    [Fact]
    public async Task The_runner_writes_all_five_stages_in_order_with_the_attempt()
    {
        Add("1");
        PoolRunner? runner = null;
        var seen = new List<(string? Stage, int? Attempt)>();
        void Note() { var s = _state.Slots().Single(); seen.Add((s.Stage, s.Attempt)); }

        runner = Runner(async id =>
        {
            Note();
            runner!.ReportStage(id, PoolStages.Review(1));
            Note();
            runner.ReportStage(id, PoolStages.Approve);
            Note();
            // The merging stage is written by the runner after implement returns; the fake integration reads it.
            return Result(id, ImplementOutcome.Published);
        });
        _tasks.Integrate = _ => { Note(); return null; };

        var result = await runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        Assert.Single(result.Done);
        Assert.Equal(
            [(PoolStages.Build, (int?)1), ("review round 1", 1), (PoolStages.Approve, 1), (PoolStages.Merging, 1)],
            seen.ToArray());
        Assert.Empty(_state.Slots());
    }

    [Fact]
    public async Task The_merge_is_stored_as_a_run_of_the_task_under_the_pool_run_with_the_attempt()
    {
        Add("1");
        var store = new AgentRunStore(_workspace, "demo");
        var recorder = new AgentRunRecorder(store, _clock);
        PoolRunner? runner = null;
        runner = Runner(id =>
        {
            // The pipeline's own records go under the pool run too.
            recorder.Begin(id, AgentRunRoles.Builder, 1).End(true, null);
            return Task.FromResult(Result(id, ImplementOutcome.Published));
        }, agentRuns: recorder);
        _tasks.Integrate = _ => new IntegrationResult(true, "Merged.");

        await runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        var runs = store.ForTask("1");
        Assert.Equal([AgentRunRoles.Builder, AgentRunRoles.Merge], runs.Select(r => r.Role));
        Assert.All(runs, r => Assert.Equal(runner.CurrentRunId, r.PipelineRunId));
        Assert.NotNull(runner.CurrentRunId);
        Assert.All(runs, r => Assert.Equal(1, r.Attempt));
        Assert.True(runs[1].Succeeded);
        Assert.Equal(0m, runs[1].CostUsd);
    }

    [Fact]
    public async Task The_triage_stage_is_written_before_the_task_is_prepared()
    {
        Add("1");
        string? during = null;
        _tasks.Untriaged.Add("1");
        _tasks.Retriage = _ =>
        {
            during ??= _state.Slots().SingleOrDefault()?.Stage;
            return new PoolTriage(PoolTriageState.AgentReady, "Clear.");
        };

        await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Equal(PoolStages.Triage, during);
    }

    [Fact]
    public void An_old_database_is_migrated_to_LatestVersion_and_gets_the_new_stage_columns()
    {
        // The stage columns are migration 016.
        var path = Path.Combine(_temp, "old");
        var old = new Ws(path);
        using (var connection = old.Open())
        {
            Run(connection, "INSERT INTO pool_status (project_key, work_item_id, state, detail, since) VALUES ('demo', '9', 'running', 'slot 1', '2026-11-28T01:00:00.0000000+00:00')");
            Run(connection, "ALTER TABLE pool_status DROP COLUMN stage; ALTER TABLE pool_status DROP COLUMN attempt; ALTER TABLE pool_status DROP COLUMN stage_since; ALTER TABLE pool_status DROP COLUMN step; ALTER TABLE task_locks DROP COLUMN token; ALTER TABLE task_locks DROP COLUMN expires_at; ALTER TABLE project_locks DROP COLUMN token; ALTER TABLE project_locks DROP COLUMN expires_at; DELETE FROM schema_version WHERE version >= 16; DROP TABLE kb_proposals; DROP TABLE kb_rejected_proposals; ALTER TABLE pool_integration DROP COLUMN reviewed_head_sha; ALTER TABLE projects DROP COLUMN last_intake_note; ALTER TABLE projects DROP COLUMN last_intake_at; ALTER TABLE projects DROP COLUMN last_synced_at; DROP INDEX IF EXISTS ix_pool_run_events_project; ALTER TABLE pool_run_events DROP COLUMN project_key; ALTER TABLE runs DROP COLUMN model; ALTER TABLE runs DROP COLUMN model_source; ALTER TABLE runs DROP COLUMN effort; ALTER TABLE runs DROP COLUMN effort_source; ALTER TABLE pool_parked DROP COLUMN code; ALTER TABLE pool_decisions DROP COLUMN chosen_option; ALTER TABLE pool_decisions DROP COLUMN options_json; ALTER TABLE pool_decisions DROP COLUMN carried_from;");
        }

        SqliteConnection.ClearAllPools();
        var reopened = new Ws(path);
        using (var connection = reopened.Open())
        {
            using var columns = connection.CreateCommand();
            columns.CommandText = "SELECT name FROM pragma_table_info('pool_status')";
            var names = new List<string>();
            using (var reader = columns.ExecuteReader())
            {
                while (reader.Read())
                {
                    names.Add(reader.GetString(0));
                }
            }

            Assert.Contains("stage", names);
            Assert.Contains("attempt", names);
            Assert.Contains("stage_since", names);

            using var version = connection.CreateCommand();
            version.CommandText = "SELECT MAX(version) FROM schema_version";
            Assert.Equal((long)Ws.LatestVersion, Convert.ToInt64(version.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture));
        }

        var slot = Assert.Single(new PoolStateStore(reopened, "demo").Slots());
        Assert.Equal("9", slot.WorkItemId);
        Assert.Null(slot.Stage);
        Assert.Null(slot.Attempt);
        Assert.Null(slot.StageSince);
    }

    private static void Run(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // ---------- 232: paths come from triage, tasks with disjoint paths run together ----------

    [Fact]
    public async Task Two_tasks_with_disjoint_triage_paths_run_together_with_concurrency_two()
    {
        Add("1", "2");
        _config = _config with { Concurrency = 2 };
        _tasks.Infos["1"] = new PoolTaskInfo("One", string.Empty, ["src/Pool/**", "tests/Pool/**"], [], PathSource: PathSource.Triage);
        _tasks.Infos["2"] = new PoolTaskInfo("Two", string.Empty, ["src/Prompts/**", "tests/Prompts/**"], [], PathSource: PathSource.Triage);
        var running = 0;
        var peak = 0;
        var together = new TaskCompletionSource();

        var result = await RunAsync(async id =>
        {
            var now = Interlocked.Increment(ref running);
            peak = Math.Max(peak, now);
            if (now == 2)
            {
                together.TrySetResult();
            }

            await Wait.ForAsync(together.Task, "both tasks to run at the same time");
            Interlocked.Decrement(ref running);
            return Result(id, ImplementOutcome.Published);
        });

        Assert.Equal(2, peak);
        Assert.Equal(2, result.Done.Count);
    }

    // ---------- pool.maxTasksInFlight (ADR 0272): the slot is free while a task is in the gate ----------

    [Fact]
    public void MaxTasksInFlight_defaults_to_off_and_a_negative_value_is_a_problem()
    {
        Assert.Equal(0, new PoolConfig().MaxTasksInFlight);
        Assert.Equal(0, Autopilot.Core.Config.ConfigLoader.Parse("""{ "pool": { "unattended": true } }""").Pool.MaxTasksInFlight);
        var config = Autopilot.Core.Config.ConfigLoader.Parse("""{ "pool": { "maxTasksInFlight": 3 } }""");
        Assert.Equal(3, config.Pool.MaxTasksInFlight);
        Assert.Contains(Autopilot.Core.Config.ConfigLoader.Validate(config with { Pool = config.Pool with { MaxTasksInFlight = -1 } }), p => p.Contains("pool.maxTasksInFlight", StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_one_slot_and_a_cap_a_second_task_starts_while_the_first_is_in_the_gate()
    {
        Add("1", "2");
        _config = _config with { Concurrency = 1, MaxTasksInFlight = 2 };
        var secondStarted = new TaskCompletionSource();
        PoolRunner? runner = null;
        PoolSlot? firstWhileSecondRuns = null;
        PoolSlot? secondWhileFirstInGate = null;
        runner = Runner(async id =>
        {
            if (id == "1")
            {
                runner!.ReportStage(id, PoolStages.Approve);
                await Wait.ForAsync(secondStarted.Task, "task 2 to start while task 1 is in the gate");
                var slots = _state.Slots();
                firstWhileSecondRuns = slots.Single(s => s.WorkItemId == "1");
                secondWhileFirstInGate = slots.Single(s => s.WorkItemId == "2");
            }
            else
            {
                secondStarted.TrySetResult();
                await WaitAsync(() => firstWhileSecondRuns is not null);
            }

            return Result(id, ImplementOutcome.Published);
        });

        var result = await runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        Assert.Equal(2, result.Done.Count);
        Assert.True(firstWhileSecondRuns!.InGate);
        Assert.Equal(PoolSlot.GateDetail, firstWhileSecondRuns.Detail);
        Assert.False(secondWhileFirstInGate!.InGate);
        Assert.Equal("slot 1", secondWhileFirstInGate.Detail);
    }

    [Fact]
    public async Task With_the_cap_off_a_task_in_the_gate_keeps_its_slot()
    {
        Add("1", "2");
        _config = _config with { Concurrency = 1, MaxTasksInFlight = 0 };
        var started = new List<string>();
        PoolRunner? runner = null;
        var release = new TaskCompletionSource();
        runner = Runner(async id =>
        {
            lock (started) { started.Add(id); }
            if (id == "1")
            {
                runner!.ReportStage(id, PoolStages.Approve);
                await release.Task;
            }

            return Result(id, ImplementOutcome.Published);
        });

        var run = runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);
        await WaitAsync(() => _state.Slots().Any(s => s.WorkItemId == "1" && s.Stage == PoolStages.Approve) && _state.Slots().Any(s => s.WorkItemId == "2" && s.State == "waiting"));
        lock (started) { Assert.Equal(["1"], started); }
        Assert.False(_state.Slots().Single(s => s.WorkItemId == "1").InGate);
        release.SetResult();
        await run;
    }

    [Fact]
    public async Task At_the_cap_on_tasks_in_flight_no_new_task_starts_even_with_a_free_slot_and_the_wait_text_names_the_cap()
    {
        Add("1", "2", "3");
        _config = _config with { Concurrency = 2, MaxTasksInFlight = 2 };
        var started = new List<string>();
        var release = new TaskCompletionSource();
        PoolRunner? runner = null;
        runner = Runner(async id =>
        {
            lock (started) { started.Add(id); }
            if (id == "1")
            {
                runner!.ReportStage(id, PoolStages.Approve);
            }

            await release.Task;
            return Result(id, ImplementOutcome.Published);
        });

        var run = runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);
        await WaitAsync(() => _state.Slots().Count(s => s.State == "running") == 2 && _state.Slots().Any(s => s.InGate) && _state.Slots().Any(s => s.State == "waiting"));
        var held = _state.Slots().Single(s => s.State == "waiting");
        Assert.Contains("pool.maxTasksInFlight", held.Detail, StringComparison.Ordinal);
        Assert.Equal(PoolWaitCodes.InFlightLimit, PoolWaiting.Classify(held.WorkItemId, "ready", null, held, null, false).Code);
        // One slot is free (task 1 is in the gate, one other task holds a slot of two), yet the third task did not start.
        Assert.Equal(1, _state.Slots().Count(s => s.State == "running" && !s.InGate));
        lock (started) { Assert.DoesNotContain(held.WorkItemId, started); }

        release.SetResult();
        var result = await run;
        Assert.Equal(3, result.Done.Count);
    }

    [Fact]
    public async Task A_task_back_from_the_gate_for_a_fix_round_gets_the_next_free_slot_before_a_new_task()
    {
        Add("1", "2", "3");
        _config = _config with { Concurrency = 1, MaxTasksInFlight = 3 };
        var order = new List<string>();
        var secondStarted = new TaskCompletionSource();
        var secondMayEnd = new TaskCompletionSource();
        PoolRunner? runner = null;
        runner = Runner(async id =>
        {
            if (id == "1")
            {
                runner!.ReportStage(id, PoolStages.Approve);
                await Wait.ForAsync(secondStarted.Task, "task 2 to take the free slot");
                // The gate wants a fix round: the slot is busy with task 2, and task 3 is queued.
                var back = runner.ResumeSlotAsync(id, CancellationToken.None);
                secondMayEnd.SetResult();
                await Wait.ForAsync(back, "task 1 to get a slot for its fix round");
                lock (order) { order.Add("1 fix round"); }
            }
            else if (secondStarted.TrySetResult())
            {
                // The pool picks which queued task takes the free slot; the other one stays queued behind it.
                lock (order) { order.Add("new task 1"); }
                await Wait.ForAsync(secondMayEnd.Task, "task 1 to ask for its slot");
                await WaitAsync(() => runner!.GateSlots.Wanting().Contains("1"));
            }
            else
            {
                lock (order) { order.Add("new task 2"); }
            }

            return Result(id, ImplementOutcome.Published);
        });

        var result = await runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        Assert.Equal(3, result.Done.Count);
        Assert.Equal(["new task 1", "1 fix round", "new task 2"], order);
    }

    [Fact]
    public async Task A_waiting_task_says_in_plain_words_which_paths_collide()
    {
        Add("1", "2");
        _config = _config with { Concurrency = 2, Overlap = PoolOverlapModes.Strict };
        _tasks.Infos["1"] = new PoolTaskInfo("One", string.Empty, ["src/Pool/**"], [], PathSource: PathSource.Triage);
        _tasks.Infos["2"] = new PoolTaskInfo("Two", string.Empty, ["src/Pool/**"], [], PathSource: PathSource.Triage);
        var release = new TaskCompletionSource();
        var run = RunAsync(async id => { await release.Task; return Result(id, ImplementOutcome.Published); });

        await WaitAsync(() => _state.Slots().Any(s => s.WorkItemId == "2" && s.State == "waiting"));
        Assert.Equal("shares files with task 1 (both change src/Pool/**)", _state.Slots().Single(s => s.WorkItemId == "2").Detail);
        release.SetResult();
        await run;
    }

    [Fact]
    public async Task A_task_without_known_paths_holds_others_back_until_its_triage_gives_them()
    {
        Add("1", "2");
        _config = _config with { Concurrency = 2, Overlap = PoolOverlapModes.Strict };
        _tasks.Infos["1"] = new PoolTaskInfo("One", string.Empty, ["src/**"], [], PathSource: PathSource.Project);
        _tasks.Infos["2"] = new PoolTaskInfo("Two", string.Empty, ["src/b/**"], [], PathSource: PathSource.Triage);
        var started = new List<string>();
        var release = new TaskCompletionSource();
        var run = RunAsync(async id =>
        {
            lock (started) { started.Add(id); }
            await release.Task;
            return Result(id, ImplementOutcome.Published);
        });

        await WaitAsync(() => _state.Slots().Any(s => s.WorkItemId == "2" && s.State == "waiting"));
        var detail = _state.Slots().Single(s => s.WorkItemId == "2").Detail;
        Assert.Contains("shares files with task 1", detail, StringComparison.Ordinal);
        Assert.Contains("expected paths of task 1 are not known yet", detail, StringComparison.Ordinal);

        // Triage of task 1 finishes and narrows its paths: task 2 may start beside it.
        _tasks.Infos["1"] = new PoolTaskInfo("One", string.Empty, ["src/a/**"], [], PathSource: PathSource.Triage);
        await WaitAsync(() => { lock (started) { return started.Count == 2; } });
        release.SetResult();
        await run;
    }

    [Fact]
    public void Paths_overlap_only_when_a_file_can_match_both_patterns()
    {
        Assert.False(PathOverlap.Overlaps(["src/a/x.cs"], ["src/a/*.md"]));
        Assert.True(PathOverlap.Overlaps(["src/a/x.cs"], ["src/a/*.cs"]));
        Assert.True(PathOverlap.Overlaps(["src/a/x.cs"], ["src/a/x.cs"]));
        Assert.False(PathOverlap.Overlaps(["src/a/x.cs"], ["src/a/y.cs"]));
        Assert.True(PathOverlap.Overlaps(["docs/x.md"], ["**"]));
        Assert.False(PathOverlap.Overlaps(["tests/Pool/**"], ["src/Pool/**"]));
        var pair = PathOverlap.Find(["docs/**", "src/a/**"], ["src/a/z.cs"]);
        Assert.Equal(("src/a/**", "src/a/z.cs"), pair!.Value);
        Assert.Equal("src/a/** and src/a/z.cs cover the same files", PathOverlap.Describe(pair!.Value));
        Assert.Equal("both change src/a/**", PathOverlap.Describe(("src/a/**", "src/a/**")));

        // An entry with "!" names what a task leaves out: it is never an overlapping pattern.
        Assert.False(PathOverlap.Overlaps(["src/a/**", "!**/*Auth*.cs"], ["src/b/**", "!**/*Auth*.cs"]));
        Assert.False(PathOverlap.Overlaps(["!src/a/**"], ["src/a/x.cs"]));
        Assert.Equal(("src/a/**", "src/a/z.cs"), PathOverlap.Find(["!**/*Auth*.cs", "src/a/**"], ["!**/*Auth*.cs", "src/a/z.cs"])!.Value);
    }

    [Fact]
    public async Task The_real_task_source_takes_paths_from_the_text_then_from_triage_then_from_the_project()
    {
        var root = Path.Combine(_temp, "project");
        var store = new TriageStore(root);
        var items = new Dictionary<string, WorkItem>
        {
            ["1"] = new("1", "Has a line", "Do it.\nPaths: src/Line/**", []),
            ["2"] = new("2", "Triaged", "Do it.", []),
            ["3"] = new("3", "Unknown", "Do it.", ["depends-on:2"]),
            ["4"] = new("4", "Edited after triage", "Do it again.", []),
        };
        await store.SaveAsync(items["1"], new TriageResult(TriageLabel.AgentReady, "ok", ["a"], RiskLevel.Low, Topic: "other", WritePaths: ["src/Ignored/**"]), default);
        await store.SaveAsync(items["2"], new TriageResult(TriageLabel.AgentReady, "ok", ["a"], RiskLevel.Low, Topic: "settings", WritePaths: ["src/Triaged/**", "tests/Triaged/**"]), default);
        await store.SaveAsync(items["4"] with { Body = "Old text." }, new TriageResult(TriageLabel.AgentReady, "ok", ["a"], RiskLevel.Low, WritePaths: ["src/Old/**"]), default);
        var tasks = new PipelinePoolTasks(null!, new MapItems(items), store, null, null!, new AutopilotConfig { WritablePaths = ["src/**", "tests/**"] }, null);

        var line = (await tasks.DescribeAsync("1", default))!;
        Assert.Equal(["src/Line/**"], line.Paths);
        Assert.Equal(PathSource.Declared, line.PathSource);

        var triaged = (await tasks.DescribeAsync("2", default))!;
        Assert.Equal(["src/Triaged/**", "tests/Triaged/**"], triaged.Paths);
        Assert.Equal(PathSource.Triage, triaged.PathSource);
        Assert.Equal("settings", triaged.Topic);

        var unknown = (await tasks.DescribeAsync("3", default))!;
        Assert.Equal(["src/**", "tests/**"], unknown.Paths);
        Assert.Equal(PathSource.Project, unknown.PathSource);
        Assert.Equal(["2"], unknown.DependsOn);

        var stale = (await tasks.DescribeAsync("4", default))!;
        Assert.Equal(PathSource.Project, stale.PathSource); // the text changed since triage, so its paths are not trusted
    }

    private sealed class MapItems(Dictionary<string, WorkItem> items) : IWorkItemSource
    {
        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WorkItem>>([.. items.Values]);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult(items.GetValueOrDefault(id));

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;
    }

    // ---------- 234: a run that died is noticed through its heartbeat ----------

    [Fact]
    public void A_slot_and_the_locks_of_a_run_that_stopped_beating_are_released_even_when_the_process_id_lives_on()
    {
        const int dead = 100;
        var run = new ProjectRunLock(_workspace, _ => true, () => dead, _clock);
        var taskLocks = new TaskRunLock(_workspace, _ => true, () => dead, _clock);
        using var project = run.Acquire("demo", "pool run");
        using var task = taskLocks.Acquire("demo", "7", "pool run");
        _state.SetSlot("7", "running", "slot 1", _clock.GetUtcNow());
        _state.SetSlot("8", "waiting", "shares files with task 7", _clock.GetUtcNow());
        _state.Beat(dead, _clock.GetUtcNow());

        // Two minutes of silence is still a live run.
        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Empty(_state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => true, 1));
        Assert.NotNull(run.Holder("demo"));

        // A few minutes of silence is a dead one: the process id may belong to something else by now.
        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Null(run.Holder("demo"));
        Assert.Null(taskLocks.Holder("demo", "7"));
        var interrupted = _state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => true, 1);

        Assert.Equal(["7"], interrupted);
        var slot = Assert.Single(_state.Slots());
        Assert.Equal(("7", "interrupted"), (slot.WorkItemId, slot.State));
        Assert.Contains("run was interrupted", slot.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_state.Beats());
        using var again = new TaskRunLock(_workspace, _ => true, () => 1, _clock).Acquire("demo", "7", "next run");
        using var projectAgain = new ProjectRunLock(_workspace, _ => true, () => 1, _clock).Acquire("demo", "next run");
    }

    // #537: the three acceptance lines. A run dies with a task running, so its slot becomes an interrupted row.
    private void InterruptTask(string id)
    {
        Add(id);
        _state.SetSlot(id, "running", "slot 1", _clock.GetUtcNow());
        _state.Beat(100, _clock.GetUtcNow());
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal([id], _state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => false, 1));
        Assert.Equal("interrupted", Assert.Single(_state.Slots()).State);
    }

    [Fact]
    public void An_interrupted_row_of_a_task_that_left_the_pool_is_dropped_on_the_next_status_read()
    {
        InterruptTask("7");
        _pool.Remove("7");
        _state.SetSlot("7", "interrupted", "x", _clock.GetUtcNow()); // a row that outlived its task (an older build, a closed task)

        _state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => false, 1);

        Assert.Empty(_state.Slots());
    }

    [Fact]
    public void Removing_a_task_with_an_interrupted_row_deletes_the_row()
    {
        InterruptTask("7");

        Assert.True(_pool.Remove("7"));

        Assert.Empty(_state.Slots());
    }

    [Fact]
    public void Clearing_the_pool_deletes_the_interrupted_rows()
    {
        InterruptTask("7");

        _pool.Clear();

        Assert.Empty(_state.Slots());
    }

    [Fact]
    public void An_interrupted_row_of_a_closed_task_is_dropped_even_when_its_pool_item_stayed()
    {
        // Task 1034: a closed task that is still in pool_items (a tracker copy closed by sync) is not "still in the pool".
        new Autopilot.Core.Tasks.LocalTaskService(_workspace, "demo").Add("closed while interrupted");
        InterruptTask("1");
        using (var connection = _workspace.Open())
        {
            Db.Execute(connection, "UPDATE tasks SET state = 'closed' WHERE project_key = 'demo' AND number = 1");
        }

        _state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => false, 1);

        Assert.Empty(_state.Slots());
    }

    [Fact]
    public void An_interrupted_task_that_is_still_in_the_pool_stays_interrupted()
    {
        InterruptTask("7");

        _state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => false, 1);

        var slot = Assert.Single(_state.Slots());
        Assert.Equal(("7", "interrupted"), (slot.WorkItemId, slot.State));
    }

    [Fact]
    public void A_live_run_that_beats_keeps_its_slots_and_a_job_without_a_beat_is_left_alone()
    {
        _state.SetSlot("7", "running", "slot 1", _clock.GetUtcNow());
        _state.Beat(100, _clock.GetUtcNow());
        _clock.Advance(TimeSpan.FromMinutes(1));
        _state.Beat(100, _clock.GetUtcNow());
        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Empty(_state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => true, 1));
        Assert.Equal("running", Assert.Single(_state.Slots()).State);

        // The process is gone: no need to wait for the silence.
        Assert.Equal(["7"], _state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => false, 1));

        // A holder that never beats (an older build, a plain job) is not touched.
        using var job = new ProjectRunLock(_workspace, _ => true, () => 300, _clock).Acquire("demo", "job");
        _state.SetSlot("9", "running", null, _clock.GetUtcNow());
        Assert.Empty(_state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => true, 1));
    }

    private int Rows(string table)
    {
        using var connection = _workspace.Open();
        return Db.Query(connection, r => r.GetInt32(0), $"SELECT COUNT(*) FROM {table}").Single();
    }

    [Fact]
    public void A_slot_whose_lease_ran_out_is_released_even_when_its_process_id_is_alive_again()
    {
        // A holder that never beats died; a new process got its id, so isAlive says yes. Only the lease can tell.
        var expires = Db.Stamp(_clock.GetUtcNow() + PoolStateStore.DefaultStaleAfter);
        using (var connection = _workspace.Open())
        {
            Db.Execute(connection, "INSERT INTO project_locks (project_key, pid, owner, acquired_at, token, expires_at) VALUES ('demo', 100, 'job', $t, 'a', $e)", ("$t", Db.Stamp(_clock.GetUtcNow())), ("$e", expires));
            Db.Execute(connection, "INSERT INTO task_locks (project_key, work_item_id, pid, owner, acquired_at, token, expires_at) VALUES ('demo', '7', 100, 'job', $t, 'b', $e)", ("$t", Db.Stamp(_clock.GetUtcNow())), ("$e", expires));
        }

        _state.SetSlot("7", "running", "slot 1", _clock.GetUtcNow());

        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Empty(_state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => true, 1));
        Assert.Equal(1, Rows("project_locks"));

        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(["7"], _state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => true, 1));
        Assert.Equal(0, Rows("project_locks"));
        Assert.Equal(0, Rows("task_locks"));
    }

    [Fact]
    public void A_lease_that_keeps_being_renewed_is_never_released_or_taken_over()
    {
        using var project = new ProjectRunLock(_workspace, _ => true, () => 100, _clock).Acquire("demo", "job");
        using var task = new TaskRunLock(_workspace, _ => true, () => 100, _clock).Acquire("demo", "7", "job");
        _state.SetSlot("7", "running", "slot 1", _clock.GetUtcNow());

        for (var minute = 0; minute < 20; minute++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1)); // the holder's own timer renews the leases
            Assert.Empty(_state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => true, 1));
        }

        Assert.Equal("running", Assert.Single(_state.Slots()).State);
        Assert.Throws<TaskLockHeldException>(() => new TaskRunLock(_workspace, _ => true, () => 200, _clock).Acquire("demo", "7", "other"));
        Assert.Throws<RunLockHeldException>(() => new ProjectRunLock(_workspace, _ => true, () => 200, _clock).Acquire("demo", "other"));
    }

    [Fact]
    public void A_heartbeat_renews_the_leases_of_its_process_and_a_release_needs_the_token()
    {
        var taskLocks = new TaskRunLock(_workspace, _ => true, () => 100, _clock);
        var task = taskLocks.Acquire("demo", "7", "pool run");
        _state.Beat(100, _clock.GetUtcNow());
        using (var connection = _workspace.Open())
        {
            Db.Execute(connection, "UPDATE task_locks SET expires_at = $e", ("$e", Db.Stamp(_clock.GetUtcNow() - TimeSpan.FromSeconds(1))));
        }

        _clock.Advance(TimeSpan.FromSeconds(10));
        _state.Beat(100, _clock.GetUtcNow());
        Assert.NotNull(taskLocks.Holder("demo", "7"));

        // Another holder took the row over: the old handle no longer releases it.
        using (var connection = _workspace.Open())
        {
            Db.Execute(connection, "UPDATE task_locks SET token = 'taken'");
        }

        task.Dispose();
        Assert.Equal(1, Rows("task_locks"));
    }

    [Fact]
    public void A_failure_between_two_statements_of_release_dead_leaves_the_state_as_it_was()
    {
        using var task = new TaskRunLock(_workspace, _ => true, () => 100, _clock).Acquire("demo", "7", "pool run");
        _state.SetSlot("7", "running", "slot 1", _clock.GetUtcNow());
        _state.SetSlot("8", "waiting", "shares files with task 7", _clock.GetUtcNow());
        _state.Beat(100, _clock.GetUtcNow());
        _clock.Advance(TimeSpan.FromMinutes(10));

        _state.FaultInReleaseDead = () => throw new InvalidOperationException("injected");
        Assert.Throws<InvalidOperationException>(() => _state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => false, 1));

        Assert.Equal(["running", "waiting"], _state.Slots().Select(s => s.State).Order().ToArray());
        Assert.Single(_state.Beats());
        Assert.Equal(1, Rows("task_locks"));
        Assert.Empty(_state.TaskIdle());

        _state.FaultInReleaseDead = null;
        Assert.Equal(["7"], _state.ReleaseDead(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _ => false, 1));
        Assert.Equal(0, Rows("task_locks"));
    }

    [Fact]
    public void A_failure_between_two_statements_of_park_or_unpark_leaves_the_state_as_it_was()
    {
        _state.Park("7", null, "first", _clock.GetUtcNow());
        _state.SetFailures("7", 2, _clock.GetUtcNow());

        _state.FaultInPark = () => throw new InvalidOperationException("injected");
        Assert.Throws<InvalidOperationException>(() => _state.Park("7", null, "second", _clock.GetUtcNow()));
        Assert.Equal("first", Assert.Single(_state.Parked()).Reason);

        _state.FaultInUnpark = () => throw new InvalidOperationException("injected");
        Assert.Throws<InvalidOperationException>(() => _state.Unpark("7"));
        Assert.Single(_state.Parked());
        Assert.Equal(2, _state.Failures("7"));

        _state.FaultInUnpark = null;
        Assert.True(_state.Unpark("7"));
        Assert.Empty(_state.Parked());
        Assert.Equal(0, _state.Failures("7"));
    }

    [Fact]
    public async Task The_next_run_after_a_killed_one_takes_over_its_task_and_says_so()
    {
        Add("7");
        const int dead = 100;
        _pid = 1;
        // What the killed run left: the project lock, the task lock, a running slot and an old heartbeat.
        var killedProject = new ProjectRunLock(_workspace, _ => true, () => dead, _clock).Acquire("demo", "pool run");
        var killedTask = new TaskRunLock(_workspace, _ => true, () => dead, _clock).Acquire("demo", "7", "pool run");
        _state.SetSlot("7", "running", "slot 1", _clock.GetUtcNow());
        _state.Beat(dead, _clock.GetUtcNow());
        _clock.Advance(TimeSpan.FromMinutes(10));
        _tasks.Leftovers["7"] = "Kept the branch autopilot/7 left over from an earlier run as autopilot/7-attempt-1 and started the task on a new one.";

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)), alive: pid => pid == dead);

        Assert.Equal(["7"], result.Recovered);
        Assert.Equal(["7"], result.Done.Select(d => d.WorkItemId));
        Assert.Equal(["7"], _tasks.LeftoversAsked);
        Assert.Contains("attempt-1", Assert.Single(result.CleanedUp), StringComparison.Ordinal);
        Assert.Empty(_state.Slots());
        Assert.Empty(_state.Beats());
        var report = File.ReadAllText(result.ReportPath!);
        Assert.Contains("Interrupted earlier", report, StringComparison.Ordinal);
        Assert.Contains("Cleaned up after a run that died", report, StringComparison.Ordinal);
        killedProject.Dispose();
        killedTask.Dispose();
    }

    [Fact]
    public async Task A_run_that_is_still_alive_is_not_taken_over()
    {
        Add("7");
        const int other = 100;
        _clock.Advance(TimeSpan.Zero);
        using var live = new ProjectRunLock(_workspace, _ => true, () => other, _clock).Acquire("demo", "pool run");
        _state.Beat(other, _clock.GetUtcNow());

        await Assert.ThrowsAsync<RunLockHeldException>(() => RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)), alive: _ => true));
        Assert.Empty(_tasks.LeftoversAsked);
    }

    [Fact]
    public async Task A_running_pool_beats_and_removes_its_beat_when_it_ends()
    {
        Add("7");
        var release = new TaskCompletionSource();
        var run = RunAsync(async id => { await release.Task; return Result(id, ImplementOutcome.Published); });

        await WaitAsync(() => _state.Beats().Count == 1);
        var first = _state.Beats()[0].At;
        _clock.Advance(TimeSpan.FromMinutes(1));
        await WaitAsync(() => _state.Beats()[0].At > first);
        release.SetResult();
        await run;

        Assert.Empty(_state.Beats());
    }

    [Fact]
    public async Task A_task_whose_lock_another_run_holds_is_not_cleaned_up()
    {
        Add("7");
        using var held = new TaskRunLock(_workspace, _ => true, () => 777, _clock).Acquire("demo", "7", "another pool");

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)), alive: pid => pid == 777);

        Assert.Empty(_tasks.LeftoversAsked);
        Assert.Contains("already being worked on", Assert.Single(result.NotReached), StringComparison.Ordinal);
    }

    // ---------- 235: a budget stop is a pool state, not a task failure ----------

    [Fact]
    public async Task A_budget_that_runs_out_before_the_master_classifies_a_failure_keeps_the_task_queued_and_uses_no_retry()
    {
        Add("1", "2");
        _config = _config with { Budget = new PoolBudgetConfig { MaxAgentRuns = 1 } };
        var calls = 0;

        var result = await RunAsync(id => { calls++; return Task.FromResult(Result(id, ImplementOutcome.Failed, "Build failed: 3 tests red")); });

        Assert.Equal(1, calls);
        Assert.Empty(_state.Decisions()); // no 'failure / Task' decision
        Assert.Empty(_state.Parked());
        Assert.Empty(result.Parked);
        Assert.Empty(result.Rejected);
        Assert.Equal(["1", "2"], _pool.List().Select(e => e.WorkItemId)); // both stay queued
        Assert.Contains("budget of 1 agent runs", result.StoppedBecause, StringComparison.Ordinal);
        Assert.Equal(["1"], _tasks.Retried); // the failed attempt's branch is set aside, but the retry counter is untouched
        Assert.Empty(_tasks.Answers);
    }

    [Fact]
    public async Task A_budget_that_runs_out_before_the_master_answers_does_not_park_the_task()
    {
        Add("1");
        _tasks.Questions["1"] = "Which order?";
        var looks = 0;

        // The usage limit is reached between the pool starting the task and the task asking the master.
        var result = await Runner(id => Task.FromResult(Result(id, ImplementOutcome.Published)), usage: () => ++looks == 1 ? 10 : 90)
            .RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        Assert.Empty(_master.Asked);
        Assert.Empty(_state.Decisions());
        Assert.Empty(_state.Parked());
        Assert.Empty(result.Parked);
        Assert.Equal(["1"], _pool.List().Select(e => e.WorkItemId));
        Assert.Contains("usage is 90%", result.StoppedBecause, StringComparison.Ordinal);
        Assert.StartsWith("Budget used up", _state.CurrentPause()!.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_used_up_budget_shows_as_a_pool_state_with_the_time_it_resets()
    {
        Add("1", "2", "3");
        _config = _config with { Budget = new PoolBudgetConfig { MaxAgentRuns = 2 } };
        var start = _clock.GetUtcNow();

        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Equal(2, result.Done.Count);
        var pause = _state.CurrentPause();
        Assert.NotNull(pause);
        Assert.StartsWith("Budget used up, resets at 2026-11-29 01:00", pause.Reason, StringComparison.Ordinal);
        Assert.Equal(start.AddHours(24), pause.RetryAt);
    }

    [Fact]
    public async Task A_budget_pause_does_not_block_the_next_run_once_the_budget_has_room()
    {
        Add("1", "2");
        _config = _config with { Budget = new PoolBudgetConfig { MaxAgentRuns = 1 } };
        await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));
        Assert.NotNull(_state.CurrentPause());

        // A person raises the limit: the stored pause is only a message, so the pool runs at once.
        _config = _config with { Budget = new PoolBudgetConfig { MaxAgentRuns = 5 } };
        var result = await RunAsync(id => Task.FromResult(Result(id, ImplementOutcome.Published)));

        Assert.Equal(["2"], result.Done.Select(d => d.WorkItemId));
        Assert.Null(result.StoppedBecause);
        Assert.Null(_state.CurrentPause());
    }

    [Fact]
    public async Task The_budget_resets_when_the_oldest_counted_run_leaves_the_window()
    {
        var at = _clock.GetUtcNow();
        _state.CountAgentRun("1", "implement", at.AddHours(-20));
        _state.CountAgentRun("2", "implement", at.AddHours(-3));
        _state.CountAgentRun("3", "implement", at.AddHours(-30)); // outside the window, does not count

        Assert.Equal(at.AddHours(4), _state.BudgetResetsAt(at, 2)); // the 20-hour-old run leaves in 4 hours
        Assert.Equal(at.AddHours(21), _state.BudgetResetsAt(at, 1)); // both must leave
        Assert.Null(_state.BudgetResetsAt(at, 3));
        await Task.CompletedTask;
    }
}
