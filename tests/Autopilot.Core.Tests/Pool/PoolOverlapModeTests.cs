using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>The three overlap modes: when a task waits for a running one because of its Paths.</summary>
public sealed class PoolOverlapModeTests : IDisposable
{
    private static readonly IReadOnlyList<string> Hot =
    [
        "src/Autopilot.Web/wwwroot/app.css",
        "src/Autopilot.Web/Endpoints.cs",
        "src/Autopilot.Cli/CliApp.cs",
        "**/*.csproj",
        "src/Autopilot.Core/Workspace/Migrations",
    ];

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly PoolRunEventStore _events;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 11, 29, 1, 0, 0, TimeSpan.Zero));
    private readonly FakeMaster _master = new();
    private readonly FakeTasks _tasks = new();
    private PoolConfig _config = new() { Unattended = true };

    public PoolOverlapModeTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
        _events = new PoolRunEventStore(_workspace, "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private static bool Waits(string[] first, string[] second, string mode = PoolOverlapModes.SerialList) =>
        PathOverlap.Find(first, second, mode, Hot) is not null;

    [Fact]
    public void The_default_mode_never_waits_and_has_no_hot_files()
    {
        var pool = new AutopilotConfig().Pool;
        Assert.Equal("off", pool.Overlap);
        Assert.Empty(pool.SerialPaths);
        Assert.Empty(ConfigLoader.Validate(new AutopilotConfig()));
        Assert.Equal("strict", ConfigLoader.Parse("""{ "pool": { "overlap": "strict", "serialPaths": ["a.txt"] } }""").Pool.Overlap);
        Assert.Contains(ConfigLoader.Validate(new AutopilotConfig { Pool = new PoolConfig { Overlap = "sometimes" } }), p => p.Contains("pool.overlap", StringComparison.Ordinal));
    }

    [Fact]
    public void Off_never_waits()
    {
        Assert.False(Waits(["src/a/**"], ["src/a/**"], PoolOverlapModes.Off));
        Assert.False(Waits(["src/Autopilot.Web/Endpoints.cs"], ["src/Autopilot.Web/Endpoints.cs"], PoolOverlapModes.Off));
    }

    [Fact]
    public void Strict_is_the_old_overlap_rule()
    {
        Assert.True(Waits(["src/a/**"], ["src/a/b/*.cs"], PoolOverlapModes.Strict));
        Assert.True(Waits(["src/**"], ["src/x/y.cs"], PoolOverlapModes.Strict));
        Assert.False(Waits(["src/a/**"], ["src/b/**"], PoolOverlapModes.Strict));
    }

    [Fact]
    public void Serial_list_ignores_broad_globs_and_shared_folders()
    {
        Assert.False(Waits(["src/**"], ["src/**"]));
        Assert.False(Waits(["**"], ["**"]));
        Assert.False(Waits(["src/a/**"], ["src/a/b/*.cs"]));
        Assert.False(Waits(["src/Autopilot.Core/**"], ["src/Autopilot.Core/**"]));
        Assert.False(Waits(["src/Autopilot/**"], ["src/**"]));
        Assert.False(Waits(["src/Autopilot.Core/Pool/PoolRunner.cs"], ["src/Autopilot.Core/Pool/PoolRunner.cs"]));
        Assert.False(Waits([], []));
    }

    [Fact]
    public void Serial_list_waits_when_both_name_the_same_hot_file()
    {
        Assert.True(Waits(["src/Autopilot.Web/Endpoints.cs"], ["src/Autopilot.Web/Endpoints.cs", "docs/x.md"]));
        Assert.True(Waits(["src/Autopilot.Web/wwwroot/app.css"], ["src/Autopilot.Web/wwwroot/*"]));
        Assert.True(Waits(["src/Autopilot.Web/wwwroot/**"], ["src/Autopilot.Web/wwwroot/app.css"]));
        Assert.True(Waits(["src/Autopilot.Cli/CliApp.cs"], ["src/Autopilot.Cli/*.cs"]));
        Assert.Equal(("src/Autopilot.Cli/CliApp.cs", "src/Autopilot.Cli/CliApp.cs"),
            PathOverlap.Find(["src/Autopilot.Cli/CliApp.cs"], ["src/Autopilot.Cli/CliApp.cs"], PoolOverlapModes.SerialList, Hot));
    }

    [Fact]
    public void Serial_list_needs_both_tasks_to_name_a_hot_file_and_the_same_one()
    {
        Assert.False(Waits(["src/Autopilot.Web/Endpoints.cs"], ["src/Autopilot.Core/Pool/PoolRunner.cs"]));
        Assert.True(Waits(["src/Autopilot.Web/Endpoints.cs"], ["src/Autopilot.Web/**"])); // the folder that holds the file at its own depth
        Assert.False(Waits(["src/Autopilot.Web/Endpoints.cs"], ["src/**"]));
        Assert.False(Waits(["src/Autopilot.Web/Endpoints.cs"], ["src/Autopilot.Cli/CliApp.cs"]));
    }

    [Fact]
    public void Serial_list_serializes_project_files_and_the_migrations_folder()
    {
        Assert.True(Waits(["src/Autopilot.Core/Autopilot.Core.csproj"], ["src/Autopilot.Web/Autopilot.Web.csproj"]));
        Assert.True(Waits(["src/A/*.csproj"], ["src/B/B.csproj"]));
        Assert.False(Waits(["src/Autopilot.Core/Autopilot.Core.csproj"], ["src/Autopilot.Core/**"]));

        const string migrations = "src/Autopilot.Core/Workspace/Migrations";
        Assert.True(Waits([migrations + "/018-a.sql"], [migrations + "/019-b.sql"]));
        Assert.True(Waits([migrations + "/**"], [migrations + "/018-a.sql"]));
        Assert.True(Waits([migrations], [migrations + "/*.sql"]));
        Assert.False(Waits(["src/Autopilot.Core/**"], [migrations + "/018-a.sql"]));
    }

    [Fact]
    public void Paths_under_tests_never_count()
    {
        Assert.False(Waits(["tests/Autopilot.Web.Tests/Autopilot.Web.Tests.csproj"], ["tests/Autopilot.Core.Tests/Autopilot.Core.Tests.csproj"]));
        Assert.False(Waits(["tests/**"], ["tests/**"]));
        Assert.False(Waits(["tests/src/Autopilot.Web/Endpoints.cs"], ["src/Autopilot.Web/Endpoints.cs"]));
        Assert.False(Waits(["tests/Autopilot.Core.Tests/Autopilot.Core.Tests.csproj"], ["src/Autopilot.Core/Autopilot.Core.csproj"]));
    }

    [Fact]
    public void A_custom_list_replaces_the_default()
    {
        string[] custom = ["docs/INDEX.md"];
        Assert.True(PathOverlap.Find(["docs/INDEX.md"], ["docs/INDEX.md"], PoolOverlapModes.SerialList, custom) is not null);
        Assert.Null(PathOverlap.Find(["src/Autopilot.Web/Endpoints.cs"], ["src/Autopilot.Web/Endpoints.cs"], PoolOverlapModes.SerialList, custom));
    }

    // ---------- the runner ----------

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
                Events = _events,
                PollInterval = TimeSpan.FromMilliseconds(20),
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None).NotCrashedAsync();

    private static ImplementResult Published(string id) => new(id, ImplementOutcome.Published, "ok", "autopilot/" + id);

    private static Task WaitAsync(Func<bool> condition) => Wait.UntilAsync(condition, "the pool to reach the state the test needs");

    [Fact]
    public async Task The_default_mode_starts_up_to_concurrency_tasks_with_broad_paths()
    {
        foreach (var id in new[] { "1", "2", "3", "4" })
        {
            _pool.Add(id);
        }

        _config = _config with { Concurrency = 3 };
        _tasks.Infos["1"] = new PoolTaskInfo("One", string.Empty, ["src/**"], [], PathSource: PathSource.Triage);
        _tasks.Infos["2"] = new PoolTaskInfo("Two", string.Empty, ["src/**", "tests/**"], [], PathSource: PathSource.Declared);
        _tasks.Infos["3"] = new PoolTaskInfo("Three", string.Empty, ["**"], [], PathSource: PathSource.Project);
        _tasks.Infos["4"] = new PoolTaskInfo("Four", string.Empty, ["tests/**"], [], PathSource: PathSource.Triage);
        var started = new List<string>();
        var release = new TaskCompletionSource();
        var run = RunAsync(async id =>
        {
            lock (started) { started.Add(id); }
            await release.Task;
            return Published(id);
        });

        // The fourth task's waiting slot says the pool has looked at it and left it waiting.
        await WaitAsync(() => { lock (started) { return started.Count == 3; } });
        await WaitAsync(() => _state.Slots().Any(s => s.WorkItemId == "4" && s.State == "waiting"));
        lock (started) { Assert.Equal(3, started.Count); } // the fourth waits for a free slot, not for paths
        release.SetResult();
        Assert.Equal(4, (await run).Done.Count);
    }

    [Fact]
    public async Task A_task_gets_the_slot_number_a_finished_task_freed()
    {
        foreach (var id in new[] { "1", "2", "3" })
        {
            _pool.Add(id);
        }

        _config = _config with { Concurrency = 2 };
        var gates = new[] { "1", "2", "3" }.ToDictionary(id => id, _ => new TaskCompletionSource());
        var run = RunAsync(async id => { await gates[id].Task; return Published(id); });

        await WaitAsync(() => _state.Slots().Count(s => s.State == "running") == 2);
        Assert.Equal("slot 1", _state.Slots().Single(s => s.WorkItemId == "1").Detail);
        Assert.Equal("slot 2", _state.Slots().Single(s => s.WorkItemId == "2").Detail);
        gates["1"].SetResult();

        await WaitAsync(() => _state.Slots().Any(s => s.WorkItemId == "3" && s.State == "running"));
        Assert.Equal("slot 1", _state.Slots().Single(s => s.WorkItemId == "3").Detail); // the freed slot, not a third number
        gates["2"].SetResult();
        gates["3"].SetResult();
        Assert.Equal(3, (await run).Done.Count);
    }

    [Fact]
    public async Task Two_tasks_that_both_name_a_hot_file_wait_for_each_other_and_the_reason_is_shown()
    {
        _pool.Add("1");
        _pool.Add("2");
        _config = _config with { Concurrency = 2, Overlap = PoolOverlapModes.SerialList, SerialPaths = Hot };
        _tasks.Infos["1"] = new PoolTaskInfo("One", string.Empty, ["src/Autopilot.Web/Endpoints.cs"], [], PathSource: PathSource.Triage);
        _tasks.Infos["2"] = new PoolTaskInfo("Two", string.Empty, ["src/Autopilot.Web/Endpoints.cs", "src/B/**"], [], PathSource: PathSource.Triage);
        var release = new TaskCompletionSource();
        var run = RunAsync(async id => { await release.Task; return Published(id); });

        await WaitAsync(() => _state.Slots().Any(s => s.WorkItemId == "2" && s.State == "waiting"));
        Assert.Equal("shares files with task 1 (both change src/Autopilot.Web/Endpoints.cs)", _state.Slots().Single(s => s.WorkItemId == "2").Detail);
        release.SetResult();
        Assert.Equal(2, (await run).Done.Count);
    }

    [Fact]
    public async Task Strict_mode_keeps_one_lane_for_overlapping_globs()
    {
        _pool.Add("1");
        _pool.Add("2");
        _config = _config with { Concurrency = 2, Overlap = PoolOverlapModes.Strict };
        _tasks.Infos["1"] = new PoolTaskInfo("One", string.Empty, ["src/**"], [], PathSource: PathSource.Triage);
        _tasks.Infos["2"] = new PoolTaskInfo("Two", string.Empty, ["src/x/**"], [], PathSource: PathSource.Triage);
        var release = new TaskCompletionSource();
        var run = RunAsync(async id => { await release.Task; return Published(id); });

        await WaitAsync(() => _state.Slots().Any(s => s.WorkItemId == "2" && s.State == "waiting"));
        Assert.Contains("shares files with task 1", _state.Slots().Single(s => s.WorkItemId == "2").Detail, StringComparison.Ordinal);
        release.SetResult();
        await run;
    }

    private const string PoolTasksCs = "src/Autopilot.Core/Pool/PoolTasks.cs";

    [Fact]
    public async Task Strict_mode_keeps_tasks_on_one_file_apart_runs_disjoint_ones_together_and_stores_the_plan()
    {
        foreach (var id in new[] { "1", "2", "3" })
        {
            _pool.Add(id);
        }

        _config = _config with { Concurrency = 3, Overlap = PoolOverlapModes.Strict };
        _tasks.Infos["1"] = new PoolTaskInfo("One", string.Empty, [PoolTasksCs], [], PathSource: PathSource.Triage);
        _tasks.Infos["2"] = new PoolTaskInfo("Two", string.Empty, [PoolTasksCs, "docs/a.md"], [], PathSource: PathSource.Triage);
        _tasks.Infos["3"] = new PoolTaskInfo("Three", string.Empty, ["src/Other/x.cs"], [], PathSource: PathSource.Triage);
        var started = new List<string>();
        var release = new TaskCompletionSource();
        var run = RunAsync(async id =>
        {
            lock (started) { started.Add(id); }
            await release.Task;
            return Published(id);
        });

        await WaitAsync(() => { lock (started) { return started.Count == 2; } });
        await WaitAsync(() => _state.Plan() is { } p && p.Tasks.Any(t => t.Id == "2"));
        lock (started) { Assert.Equal(["1", "3"], started.Order()); }
        Assert.Equal($"shares files with task 1 (both change {PoolTasksCs})", _state.Slots().Single(s => s.WorkItemId == "2").Detail);
        var plan = _state.Plan()!;
        Assert.Equal($"waits for #1: both change {PoolTasksCs}", plan.Tasks.Single(t => t.Id == "2").Reason);
        release.SetResult();
        await run;
    }

    [Fact]
    public async Task Strict_mode_waits_for_a_published_task_until_it_is_merged_and_looks_again_after_a_triage()
    {
        foreach (var id in new[] { "1", "2", "3", "9" })
        {
            _pool.Add(id);
        }

        _config = _config with { Concurrency = 3, Overlap = PoolOverlapModes.Strict, Unattended = false };
        _tasks.UnmergedBranches.Add("autopilot/1");
        _tasks.Infos["1"] = new PoolTaskInfo("One", string.Empty, [PoolTasksCs], [], PathSource: PathSource.Triage);
        _tasks.Infos["2"] = new PoolTaskInfo("Two", string.Empty, [PoolTasksCs], [], PathSource: PathSource.Triage);
        _tasks.Infos["3"] = new PoolTaskInfo("Three", string.Empty, ["**"], [], PathSource: PathSource.Project); // not triaged yet
        _tasks.Infos["9"] = new PoolTaskInfo("Nine", string.Empty, ["docs/z.md"], [], PathSource: PathSource.Triage);
        var started = new List<string>();
        var holdNine = new TaskCompletionSource();
        var run = RunAsync(async id =>
        {
            lock (started) { started.Add(id); }
            if (id == "9") { await holdNine.Task; }
            return Published(id);
        });

        await WaitAsync(() => _state.Slots().Any(s => s.WorkItemId == "2" && s.State == "waiting" && s.Detail!.Contains("published and waits to be merged", StringComparison.Ordinal)));
        lock (started) { Assert.DoesNotContain("2", started); }

        // The triage of task 3 finds files nobody else touches; the merge of task 1 frees task 2.
        _tasks.Infos["3"] = new PoolTaskInfo("Three", string.Empty, ["docs/three.md"], [], PathSource: PathSource.Triage);
        _tasks.UnmergedBranches.Clear();
        await WaitAsync(() => { lock (started) { return started.Contains("2") && started.Contains("3"); } });
        holdNine.SetResult();
        await run;
    }

    [Fact]
    public async Task Strict_mode_keeps_a_task_queued_for_a_published_task_when_nothing_else_runs()
    {
        foreach (var id in new[] { "1", "2" })
        {
            _pool.Add(id);
        }

        _config = _config with { Concurrency = 2, Overlap = PoolOverlapModes.Strict, Unattended = false };
        _tasks.UnmergedBranches.Add("autopilot/1");
        _tasks.Infos["1"] = new PoolTaskInfo("One", string.Empty, [PoolTasksCs], [], PathSource: PathSource.Triage);
        _tasks.Infos["2"] = new PoolTaskInfo("Two", string.Empty, [PoolTasksCs], [], PathSource: PathSource.Triage);
        var started = new List<string>();
        var run = RunAsync(id =>
        {
            lock (started) { started.Add(id); }
            return Task.FromResult(Published(id));
        });

        // Nothing else runs once task 1 is published: task 2 stays queued; it is not parked as a dependency cycle.
        await run;
        Assert.Empty(_state.Parked());
        lock (started) { Assert.Equal(["1"], started); }
        Assert.Contains("2", _pool.List().Select(e => e.WorkItemId));
    }

    [Fact]
    public void The_analyzer_puts_unblocking_tasks_first_then_small_ones_then_queue_order()
    {
        PoolTaskInfo Info(string[] paths, params string[] dependsOn) => new("T", string.Empty, paths, dependsOn, PathSource: PathSource.Triage);
        var infos = new Dictionary<string, PoolTaskInfo>
        {
            ["a"] = Info(["a/**"]),
            ["b"] = Info(["b/1.cs", "b/2.cs"]),
            ["c"] = Info(["c/1.cs"]),
            ["d"] = Info(["d/**", "d2/**"], "e"),
            ["e"] = Info(["e/**", "e2/**", "e3/**"]),
            ["s"] = Info(["s/**"]),
        };

        var order = PoolPlanner.Order(["a", "b", "c", "d", "e", "s"], infos, new HashSet<string> { "s" });

        Assert.Equal(["s", "e", "c", "b", "a", "d"], order); // started, unblocking, then by size (c 1, b 2, a 10), d depends on e

        // Tasks that overlap an earlier one already wait for it: they keep queue order behind the free tasks.
        infos["x"] = Info(["c/**"]);
        Assert.Equal(["b", "x", "c"], PoolPlanner.Order(["x", "c", "b"], infos, new HashSet<string>()));

        var plan = PoolPlanner.Build(["c", "x", "b"], infos, [], [], new PoolConfig { Overlap = PoolOverlapModes.Strict }, DateTimeOffset.UnixEpoch);
        Assert.Equal([["c", "b"], ["x"]], plan.Waves);
        Assert.Equal("waits for #c: c/** and c/1.cs cover the same files", plan.Tasks[1].Reason);
    }

    // ---------- conflicts at merge ----------

    [Fact]
    public async Task A_merge_conflict_sends_the_task_back_once_without_using_a_retry_and_leaves_the_task_text_alone()
    {
        _pool.Add("1");
        var merges = 0;
        _tasks.Integrate = r => ++merges == 1
            ? new IntegrationResult(false, "conflict") { ConflictFiles = ["src/a.cs", "src/b.cs"] }
            : new IntegrationResult(true, "Merged.");
        var runs = 0;

        var result = await RunAsync(id => { runs++; return Task.FromResult(Published(id)); });

        Assert.Equal(2, runs);
        Assert.Single(result.Done);
        Assert.Empty(_state.Parked());
        Assert.Equal(["1"], _tasks.Retried);
        // ADR 0056: a conflict is not a change of the task, so nothing is written into its text; the files are in a pool event.
        Assert.Empty(_tasks.Answers);
        var note = Assert.Single(_events.OfKind(PoolRunEvent.DeltaAttempt));
        Assert.Equal("1", note.TaskId);
        Assert.Contains("src/a.cs, src/b.cs", note.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_merge_conflict_uses_the_retry_and_a_third_parks_the_task()
    {
        _pool.Add("1");
        _tasks.Integrate = _ => new IntegrationResult(false, "Task 1 conflicts. Conflicting files: src/a.cs.") { ConflictFiles = ["src/a.cs"] };
        var runs = 0;

        var result = await RunAsync(id => { runs++; return Task.FromResult(Published(id)); });

        Assert.Equal(3, runs); // first run, a free requeue, one retry (pool.onFailure.retries is 1)
        Assert.Empty(result.Done);
        Assert.Contains("src/a.cs", Assert.Single(_state.Parked()).Reason, StringComparison.Ordinal);
    }
}
