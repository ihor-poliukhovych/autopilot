using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Process;
using Autopilot.TestSupport;

namespace Autopilot.Cli.Tests;

[Collection(ProcessStateCollection.Name)]
public sealed class GateFactsCollectorTests
{
    private static readonly Evidence NoEvidence = new("001", null, null, null);

    /// <summary>
    /// A stand-in for dotnet, put first on PATH: "dotnet test ..." runs this script. It copies result.trx
    /// of the checked-out commit (the current folder) into the --results-directory it was given and prints
    /// a misleading summary line that must not be used for counting.
    /// The TRX is written with <c>type</c>, not <c>copy</c>: copy keeps the time stamp of the checked-out file, and
    /// the collector counts only TRX files written after the test command started (with two seconds of slack). A
    /// build slower than that, on a busy machine, made the result look old and the counts unknown.
    /// </summary>
    private const string FakeDotnet = """
        @echo off
        set RD=
        :loop
        if "%~1"=="" goto done
        if "%~1"=="--results-directory" set "RD=%~2"
        shift
        goto loop
        :done
        echo Passed!  - Failed: 0, Passed: 999, Skipped: 0, Total: 999
        if exist "%CD%\two.template" copy /y "%CD%\two.template" "%CD%\out.xml" >nul
        if "%RD%"=="" exit /b 7
        type "%CD%\result.trx" > "%RD%\r.trx"
        if exist "%CD%\cutoff.marker" exit /b 1
        """;

    internal static string Trx(int total, int notExecuted, int failed = 0) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <TestRun id="1" name="run" xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <ResultSummary outcome="Completed">
            <Counters total="{total}" executed="{total - notExecuted}" passed="{total - notExecuted - failed}" failed="{failed}" error="0" timeout="0" aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="{notExecuted}" disconnected="0" warning="0" completed="0" inProgress="0" pending="0" />
          </ResultSummary>
        </TestRun>
        """;

    private static Dictionary<string, string> Files(string trx) => new() { ["result.trx"] = trx };

    /// <summary>
    /// Puts the fake dotnet first on PATH until disposed. PATH is shared by the whole test process, so every test
    /// class that uses this is in the <see cref="ProcessStateCollection"/>: its tests run one at a time and alone.
    /// </summary>
    internal sealed class FakeDotnetOnPath : IDisposable
    {
        private readonly TempFolder _tools;
        private readonly string? _path;

        public FakeDotnetOnPath(string? script = null)
        {
            _tools = new TempFolder();
            _path = Environment.GetEnvironmentVariable("PATH");
            _tools.Write("dotnet.cmd", (script ?? FakeDotnet).Replace("\n", "\r\n", StringComparison.Ordinal));
            Environment.SetEnvironmentVariable("PATH", _tools.Path + Path.PathSeparator + _path);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("PATH", _path);
            _tools.Dispose();
        }
    }

    [Fact]
    public async Task Counts_tests_from_trx_files_on_clean_checkouts_of_base_and_branch()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        var baseCommit = await repo.Git.GetCommitAsync("main");
        var agentWorktree = Path.Combine(repo.WorktreeRoot, "001");
        await repo.Git.AddWorktreeAsync(agentWorktree, "autopilot/001", "main");
        File.WriteAllText(Path.Combine(agentWorktree, "result.trx"), Trx(5, 1));
        var head = await repo.Git.CommitAllAsync(agentWorktree, "change");
        // Uncommitted work in the agent's worktree must not reach the gate.
        File.WriteAllText(Path.Combine(agentWorktree, "result.trx"), Trx(99, 0));

        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test" } };
        var collector = new GateFactsCollector(repo.Git, config, repo.WorktreeRoot);

        var input = await collector.CollectAsync("001", baseCommit, head!, NoEvidence, CancellationToken.None);
        await repo.Git.RemoveWorktreeAsync(agentWorktree);

        Assert.True(input.Tests.BuildSucceeded);
        Assert.True(input.Tests.TestsSucceeded, input.Tests.Log);
        Assert.True(input.Tests.TestCountsKnown, input.Tests.Log);
        Assert.Equal(3, input.Tests.TestCountBefore);
        Assert.Equal(5, input.Tests.TestCountAfter);
        Assert.Equal(1, input.Tests.SkipsAdded);
        Assert.Contains("built", input.Tests.Log);
        Assert.Contains("--logger trx --results-directory", input.Tests.Log);
        Assert.Equal("result.trx", Assert.Single(input.Changes).Path);
        Assert.Same(NoEvidence, input.Evidence);
        Assert.Empty(Directory.GetDirectories(repo.WorktreeRoot));
    }

    [Fact]
    public async Task Reports_the_start_command_and_end_of_each_gate_command_to_the_progress_in_scope()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        var baseCommit = await repo.Git.GetCommitAsync("main");
        var agentWorktree = Path.Combine(repo.WorktreeRoot, "001");
        await repo.Git.AddWorktreeAsync(agentWorktree, "autopilot/001", "main");
        File.WriteAllText(Path.Combine(agentWorktree, "result.trx"), Trx(5, 0));
        var head = await repo.Git.CommitAllAsync(agentWorktree, "change");
        await repo.Git.RemoveWorktreeAsync(agentWorktree);
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test" } };
        var lines = new List<string>();
        var steps = new List<GateStepNote?>();

        using (GateProgress.Begin(new GateProgress(lines.Add, steps.Add)))
        {
            await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head!, NoEvidence, CancellationToken.None);
        }

        Assert.Null(GateProgress.Current);
        foreach (var label in new[] { "gate-base", "gate-head" })
        {
            Assert.Contains(lines, l => l.Contains($"{label} build started (limit 30 min): echo built", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.Contains($"{label} build ended with exit code 0 after 0 min", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.Contains($"{label} test started (limit 30 min): dotnet test", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.Contains($"{label} test ended with exit code 0 after 0 min", StringComparison.Ordinal));
        }

        Assert.Equal(["build", "test"], steps.OfType<GateStepNote>().Select(n => n.Name).Distinct());
        Assert.Null(steps[^1]);
        Assert.Equal(steps.Count(n => n is null), steps.Count(n => n is not null));
    }

    [Fact]
    public async Task Tells_the_progress_when_the_builds_and_tests_checks_of_the_branch_start_not_those_of_the_base()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        var baseCommit = await repo.Git.GetCommitAsync("main");
        var agentWorktree = Path.Combine(repo.WorktreeRoot, "001");
        await repo.Git.AddWorktreeAsync(agentWorktree, "autopilot/001", "main");
        File.WriteAllText(Path.Combine(agentWorktree, "result.trx"), Trx(5, 0));
        var head = await repo.Git.CommitAllAsync(agentWorktree, "change");
        await repo.Git.RemoveWorktreeAsync(agentWorktree);
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test" } };
        var started = new List<string>();
        var ended = new List<string>();

        using (GateProgress.Begin(new GateProgress(_ => { }, _ => { }, reportCheck: (check, _) => ended.Add(check), reportCheckStart: started.Add)))
        {
            await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head!, NoEvidence, CancellationToken.None);
        }

        Assert.Equal(["Builds", "Tests pass"], started);
        Assert.Equal(["Builds", "Tests pass"], ended);
    }

    [Fact]
    public async Task Runs_without_progress_when_none_is_in_scope()
    {
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        var baseCommit = await repo.Git.GetCommitAsync("main");
        var config = new AutopilotConfig
        {
            Gate = new GateConfig { Scope = "affected" },
            Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test-that-must-not-run" },
        };
        var agentWorktree = Path.Combine(repo.WorktreeRoot, "001");
        await repo.Git.AddWorktreeAsync(agentWorktree, "autopilot/001", "main");
        Directory.CreateDirectory(Path.Combine(agentWorktree, "docs"));
        File.WriteAllText(Path.Combine(agentWorktree, "docs", "A.md"), "text\n");
        var head = await repo.Git.CommitAllAsync(agentWorktree, "docs");
        await repo.Git.RemoveWorktreeAsync(agentWorktree);

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head!, NoEvidence, CancellationToken.None);

        Assert.True(input.Tests.BuildSucceeded);
    }

    [Fact]
    public async Task A_docs_only_change_with_scope_affected_builds_base_and_head_and_runs_no_tests()
    {
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        var baseCommit = await repo.Git.GetCommitAsync("main");
        var agentWorktree = Path.Combine(repo.WorktreeRoot, "001");
        await repo.Git.AddWorktreeAsync(agentWorktree, "autopilot/001", "main");
        Directory.CreateDirectory(Path.Combine(agentWorktree, "docs"));
        File.WriteAllText(Path.Combine(agentWorktree, "docs", "GATE.md"), "text\n");
        var head = await repo.Git.CommitAllAsync(agentWorktree, "docs");
        await repo.Git.RemoveWorktreeAsync(agentWorktree);

        // The test command fails when it runs: a docs-only change must not run it.
        var config = new AutopilotConfig
        {
            Gate = new GateConfig { Scope = "affected" },
            Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test-that-must-not-run" },
        };
        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head!, NoEvidence, CancellationToken.None);

        Assert.True(input.Tests.BuildSucceeded);
        Assert.True(input.Tests.TestsSucceeded, input.Tests.Log);
        Assert.True(input.Tests.TestCountsKnown, input.Tests.Log);
        Assert.Equal(input.Tests.TestCountBefore, input.Tests.TestCountAfter);
        Assert.Equal(0, input.Tests.SkipsAdded);
        Assert.Contains("tests skipped: only documentation changed", input.Tests.Log, StringComparison.Ordinal);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(input.Tests.Log, "== gate-(head|base) \\(").Count);
        Assert.DoesNotContain("--logger trx", input.Tests.Log, StringComparison.Ordinal);
        var decision = MergeGate.Evaluate(input, config);
        Assert.DoesNotContain(decision.Findings, f => f.RuleId is "tests.count" or "tests.pass");
    }

    // ADR 0236: with gate.scope "ci" the facts and the log say which filter ran and where the base result came from; a base result
    // that already exists for the base tree is used at once, with no wait for another task.
    [Fact]
    public async Task Scope_ci_names_the_filter_and_the_base_source_and_a_cached_base_is_not_waited_for()
    {
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        var baseCommit = await repo.Git.GetCommitAsync("main");
        var agentWorktree = Path.Combine(repo.WorktreeRoot, "001");
        await repo.Git.AddWorktreeAsync(agentWorktree, "autopilot/001", "main");
        Directory.CreateDirectory(Path.Combine(agentWorktree, "docs"));
        File.WriteAllText(Path.Combine(agentWorktree, "docs", "GATE.md"), "text\n");
        var head = await repo.Git.CommitAllAsync(agentWorktree, "docs");
        await repo.Git.RemoveWorktreeAsync(agentWorktree);
        var config = new AutopilotConfig
        {
            Gate = new GateConfig { Scope = "ci" },
            Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test-that-must-not-run" },
        };
        var cache = Path.Combine(repo.WorktreeRoot, "base-cache");

        var first = (await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { BaseCacheFolder = cache }
            .CollectAsync("001", baseCommit, head!, NoEvidence, CancellationToken.None)).Tests;
        var second = (await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { BaseCacheFolder = cache }
            .CollectAsync("002", baseCommit, head!, NoEvidence, CancellationToken.None)).Tests;

        Assert.Equal("a fresh run of this gate", first.BaseResultSource);
        Assert.StartsWith("the cache for base tree ", second.BaseResultSource, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.Zero, second.Waited);
        Assert.Null(second.WaitStarted);
        Assert.DoesNotContain("waiting for its result", second.Log, StringComparison.Ordinal);
        Assert.Contains("== gate-ci: test filter: none (gate scope: ci (tests skipped: only documentation changed", second.Log, StringComparison.Ordinal);
        Assert.Contains("== gate-ci: base result from the cache for base tree", second.Log, StringComparison.Ordinal);
        var input = new GateInput([], second, NoEvidence);
        Assert.Contains("\"baseResultSource\"", Autopilot.Core.Local.GateReport.Create(input, MergeGate.Evaluate(input, config), config).ToJson(), StringComparison.Ordinal);
    }

    private static async Task<(CheckoutRun Run, string Log)> RunWithSetupAsync(string? setup)
    {
        using var repo = await TestRepo.CreateAsync(Files(Trx(1, 0)));
        var commit = await repo.Git.GetCommitAsync("main");
        var config = new AutopilotConfig
        {
            Commands = new CommandsConfig { Setup = setup, Build = "echo BUILD-RAN", Test = "echo TEST-RAN" },
        };
        var collector = new GateFactsCollector(repo.Git, config, repo.WorktreeRoot);
        var log = new System.Text.StringBuilder();
        var run = await collector.BuildAndTestCommitAsync("001", "gate-head", commit, log, CancellationToken.None);
        return (run, log.ToString());
    }

    [Fact]
    public async Task Setup_runs_before_build_and_test()
    {
        var (_, log) = await RunWithSetupAsync("echo SETUP-RAN");

        var setupAt = log.IndexOf("SETUP-RAN", StringComparison.Ordinal);
        var buildAt = log.IndexOf("BUILD-RAN", StringComparison.Ordinal);
        Assert.True(setupAt >= 0, log);
        Assert.True(buildAt > setupAt, log);
    }

    [Fact]
    public async Task Failing_setup_stops_the_run_with_a_clear_message()
    {
        var (run, log) = await RunWithSetupAsync("echo SETUP-OUTPUT && exit 1");

        Assert.False(run.BuildSucceeded);
        Assert.False(run.TestsSucceeded);
        Assert.Null(run.Test);
        Assert.Contains("Setup failed", log);
        Assert.Contains("SETUP-OUTPUT", log);
        Assert.DoesNotContain("BUILD-RAN", log);
        Assert.DoesNotContain("TEST-RAN", log);
    }

    [Fact]
    public async Task Gate_skips_setup_when_the_lock_file_is_unchanged_and_reruns_when_it_changes()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["package-lock.json"] = "{\"v\":1}" });
        var cache = Path.Combine(repo.WorktreeRoot, "..", "setup-cache");
        var config = new AutopilotConfig { Commands = new CommandsConfig { Setup = "echo SETUP-RAN", Build = "echo BUILD-RAN", Test = "echo TEST-RAN" } };
        var collector = new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { SetupCacheFolder = cache };

        async Task<string> RunAt(string commit)
        {
            var log = new System.Text.StringBuilder();
            await collector.BuildAndTestCommitAsync("001", "gate-head", commit, log, CancellationToken.None);
            return log.ToString();
        }

        var first = await RunAt(await repo.Git.GetCommitAsync("main"));
        var second = await RunAt(await repo.Git.GetCommitAsync("main"));
        repo.Write("package-lock.json", "{\"v\":2}");
        await repo.Git.CommitAllAsync(repo.Root, "lock changed");
        var third = await RunAt(await repo.Git.GetCommitAsync("main"));

        Assert.Contains("SETUP-RAN", first);
        Assert.DoesNotContain("SETUP-RAN", second.Replace("setup: echo SETUP-RAN", string.Empty).Replace(": echo SETUP-RAN", string.Empty));
        Assert.Contains("setup skipped", second);
        Assert.Contains("BUILD-RAN", second);
        Assert.DoesNotContain("setup skipped", third);
        Assert.Contains("== gate-head setup: echo SETUP-RAN", third);
    }

    [Fact]
    public async Task Config_without_setup_behaves_as_before()
    {
        Assert.Null(new CommandsConfig().Setup);
        var (_, log) = await RunWithSetupAsync(null);

        Assert.DoesNotContain("setup", log);
        Assert.Contains("BUILD-RAN", log);
    }

    [Fact]
    public async Task Base_result_is_cached_per_tree_commands_and_tool_version()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        using var cache = new TempFolder();
        var baseCommit = await repo.Git.GetCommitAsync("main");
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test" } };
        GateFactsCollector Collector(AutopilotConfig c, string version = "1.0.0") =>
            new(repo.Git, c, repo.WorktreeRoot) { BaseCacheFolder = cache.Path, ToolVersion = version };

        var first = await Collector(config).CollectAsync("001", baseCommit, baseCommit, NoEvidence, CancellationToken.None);
        var key = GateFactsCollector.BaseCacheKey(await repo.Git.GetTreeAsync(baseCommit), "echo built", "dotnet test", "1.0.0");
        var cacheFile = Path.Combine(cache.Path, key + ".json");
        var second = await Collector(config).CollectAsync("001", baseCommit, baseCommit, NoEvidence, CancellationToken.None);
        var otherVersion = await Collector(config, "1.0.1").CollectAsync("001", baseCommit, baseCommit, NoEvidence, CancellationToken.None);
        var otherTest = await Collector(config with { Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test --no-build" } })
            .CollectAsync("001", baseCommit, baseCommit, NoEvidence, CancellationToken.None);

        Assert.True(File.Exists(cacheFile));
        Assert.Contains("base result cached in", first.Tests.Log, StringComparison.Ordinal);
        Assert.DoesNotContain("reused the cached result", first.Tests.Log, StringComparison.Ordinal);
        Assert.Contains($"reused the cached result in {cacheFile}", second.Tests.Log, StringComparison.Ordinal);
        // The first run stored the head result for this commit too (task 1001), so the second run builds nothing.
        Assert.DoesNotContain(second.Tests.Log.Split('\n'), l => l.StartsWith("== gate-", StringComparison.Ordinal) && l.Contains("echo built", StringComparison.Ordinal));
        Assert.Contains(second.Tests.Log.Split('\n'), l => l.StartsWith("== gate-head", StringComparison.Ordinal) && l.Contains("reused the cached result", StringComparison.Ordinal));
        Assert.Equal(3, second.Tests.TestCountBefore);
        Assert.True(second.Tests.TestCountsKnown);
        Assert.DoesNotContain("reused the cached result", otherVersion.Tests.Log, StringComparison.Ordinal);
        Assert.DoesNotContain("reused the cached result", otherTest.Tests.Log, StringComparison.Ordinal);
        Assert.Equal(3, Directory.GetFiles(cache.Path, "*.json").Length);
    }

    [Fact]
    public async Task Two_gates_with_the_same_base_at_the_same_time_build_and_test_it_once()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        using var cache = new TempFolder();
        var baseCommit = await repo.Git.GetCommitAsync("main");
        var heads = new List<string>();
        foreach (var name in new[] { "a", "b" })
        {
            await repo.GitAsync("checkout", "-q", "-b", name, "main");
            repo.Write(name + ".txt", name);
            await repo.Git.CommitAllAsync(repo.Root, name);
            heads.Add(await repo.Git.GetCommitAsync(name));
        }

        // Every build leaves a file. The ping keeps the base build open long enough for the other gate to arrive
        // while it runs; the result does not depend on it (a gate that arrives later reads the cached result).
        var builds = cache.Combine("builds");
        Directory.CreateDirectory(builds);
        var config = new AutopilotConfig
        {
            Commands = new CommandsConfig { Build = $"ping -n 3 127.0.0.1 >nul & for %I in (.) do echo built> \"{builds}{Path.DirectorySeparatorChar}%~nxI.txt\"", Test = "dotnet test" },
        };
        var cacheFolder = cache.Combine("gate-base");
        GateFactsCollector Collector() => new(repo.Git, config, repo.WorktreeRoot) { BaseCacheFolder = cacheFolder };

        var both = await Task.WhenAll(
            Collector().CollectAsync("001", baseCommit, heads[0], NoEvidence, CancellationToken.None),
            Collector().CollectAsync("002", baseCommit, heads[1], NoEvidence, CancellationToken.None));

        Assert.Equal(3, Directory.GetFiles(builds).Length); // one base, two branches
        Assert.All(both, g => Assert.Equal(3, g.Tests.TestCountBefore));
        Assert.All(both, g => Assert.True(g.Tests.TestCountsKnown));
    }

    [Fact]
    public async Task A_gate_that_starts_again_after_the_head_tests_passed_reuses_the_cached_head_result_and_runs_nothing()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        using var cache = new TempFolder();
        var baseCommit = await repo.Git.GetCommitAsync("main");
        await repo.GitAsync("checkout", "-q", "-b", "task", "main");
        repo.Write("new.txt", "new");
        await repo.Git.CommitAllAsync(repo.Root, "change");
        var head = await repo.Git.GetCommitAsync("task");
        var builds = cache.Combine("builds.txt");
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = $"echo x>> \"{builds}\"", Test = "dotnet test" } };
        GateFactsCollector Collector() => new(repo.Git, config, repo.WorktreeRoot) { BaseCacheFolder = cache.Combine("gate-base") };

        var first = await Collector().CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);
        var buildsAfterFirst = File.ReadAllLines(builds).Length;
        var second = await Collector().CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        Assert.Equal(2, buildsAfterFirst); // the base and the head
        Assert.DoesNotContain(first.Tests.Log.Split('\n'), l => l.StartsWith("== gate-head", StringComparison.Ordinal) && l.Contains("reused", StringComparison.Ordinal));
        Assert.Contains(second.Tests.Log.Split('\n'), l => l.StartsWith("== gate-head", StringComparison.Ordinal) && l.Contains("reused the cached result", StringComparison.Ordinal));
        Assert.Equal(buildsAfterFirst, File.ReadAllLines(builds).Length); // neither build ran again
        Assert.True(second.Tests.TestsSucceeded);
        Assert.Equal(first.Tests.TestCountAfter, second.Tests.TestCountAfter);
    }

    [Fact]
    public async Task A_cached_result_of_an_equal_tree_that_was_not_made_by_this_head_is_not_reused_for_it()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        using var cache = new TempFolder();
        var baseCommit = await repo.Git.GetCommitAsync("main");
        var builds = cache.Combine("builds.txt");
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = $"echo x>> \"{builds}\"", Test = "dotnet test" } };
        GateFactsCollector Collector() => new(repo.Git, config, repo.WorktreeRoot) { BaseCacheFolder = cache.Combine("gate-base") };

        // Only a base result is cached for this tree: the head, the same commit, was never tested as a head.
        var gate = await Collector().CollectAsync("001", baseCommit, baseCommit, NoEvidence, CancellationToken.None);

        Assert.DoesNotContain(gate.Tests.Log.Split('\n'), l => l.StartsWith("== gate-head", StringComparison.Ordinal) && l.Contains("reused", StringComparison.Ordinal));
    }

    /// <summary>A clock that moves one minute every time it is read, so a wait has a length without any sleeping.</summary>
    private sealed class SteppingClock : TimeProvider
    {
        private long _reads;

        public override DateTimeOffset GetUtcNow() =>
            new DateTimeOffset(2026, 12, 6, 11, 2, 0, TimeSpan.Zero).AddMinutes(Interlocked.Increment(ref _reads));
    }

    [Fact]
    public async Task A_gate_that_waits_for_another_tasks_base_result_measures_the_wait_apart_from_its_own_work()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        using var cache = new TempFolder();
        var baseCommit = await repo.Git.GetCommitAsync("main");
        var heads = new List<string>();
        foreach (var name in new[] { "a", "b" })
        {
            await repo.GitAsync("checkout", "-q", "-b", name, "main");
            repo.Write(name + ".txt", name);
            await repo.Git.CommitAllAsync(repo.Root, name);
            heads.Add(await repo.Git.GetCommitAsync(name));
        }

        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "ping -n 3 127.0.0.1 >nul & echo built", Test = "dotnet test" } };
        var cacheFolder = cache.Combine("gate-base");
        GateFactsCollector Collector() => new(repo.Git, config, repo.WorktreeRoot) { BaseCacheFolder = cacheFolder, Clock = new SteppingClock() };

        var both = await Task.WhenAll(
            Collector().CollectAsync("001", baseCommit, heads[0], NoEvidence, CancellationToken.None),
            Collector().CollectAsync("002", baseCommit, heads[1], NoEvidence, CancellationToken.None));

        // Which gate arrives second is not fixed, and one that arrives after the first has finished reads the cache and
        // does not wait at all. What is fixed: a gate that says it waited has measured it, and the others measured nothing.
        foreach (var gate in both)
        {
            var waited = gate.Tests.Log.Contains("waiting for its result", StringComparison.Ordinal);
            Assert.Equal(waited, gate.Tests.Waited > TimeSpan.Zero);
            Assert.Equal(waited, gate.Tests.WaitStarted is not null);
            Assert.Equal(waited, gate.Tests.Log.Contains("-> waited 1 min for the other task (not this gate's own time)", StringComparison.Ordinal));
        }

        Assert.True(both.Count(g => g.Tests.Waited > TimeSpan.Zero) <= 1);
    }

    [Fact]
    public async Task A_test_command_that_ends_without_complete_results_is_cut_off_and_its_count_is_not_a_drop()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        // Task 762: the test process was killed. The projects that had finished left 5208 passed tests of 5929.
        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(5929, 0)));
        using var cache = new TempFolder();
        var baseCommit = await repo.Git.GetCommitAsync("main");
        await repo.GitAsync("checkout", "-q", "-b", "work", "main");
        repo.Write("result.trx", Trx(5208, 0));
        repo.Write("cutoff.marker", "the fake dotnet ends with exit code 1 after it wrote the results");
        await repo.Git.CommitAllAsync(repo.Root, "change");
        var head = await repo.Git.GetCommitAsync("work");
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test" } };
        var collector = new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { BaseCacheFolder = cache.Path };

        var input = await collector.CollectAsync("762", baseCommit, head, NoEvidence, CancellationToken.None);

        Assert.True(input.Tests.TestsCutOff, input.Tests.Log);
        Assert.False(input.Tests.TestsSucceeded);
        Assert.Contains("the run was cut off", input.Tests.Log, StringComparison.Ordinal);
        var rules = MergeGate.Evaluate(input, config).Findings.Select(f => f.RuleId).ToList();
        Assert.Contains(MergeGate.TestsCutOffRule, rules);
        Assert.DoesNotContain("tests.count", rules);
        Assert.DoesNotContain("tests.pass", rules);
        // A cut-off run is never kept as the result of its tree: only the base is cached.
        Assert.Single(Directory.GetFiles(cache.Path));
    }

    [Fact]
    public async Task A_merge_commit_with_the_files_of_a_checked_branch_is_not_built_again_as_the_next_base()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        using var cache = new TempFolder();
        var baseCommit = await repo.Git.GetCommitAsync("main");
        await repo.GitAsync("checkout", "-q", "-b", "task");
        repo.Write("src/one.cs", "class One {}\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "task");
        var head = await repo.Git.GetCommitAsync("task");
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test" } };
        var collector = new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { BaseCacheFolder = cache.Path };
        var gate = await collector.CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        // The integration branch merges the task with a merge commit: a new commit, the same files.
        await repo.GitAsync("checkout", "-q", "main");
        await repo.GitAsync("-c", "user.name=t", "-c", "user.email=t@t", "merge", "-q", "--no-ff", "-m", "merge task", "task");
        var merged = await repo.Git.GetCommitAsync("main");
        var next = await collector.CollectAsync("002", merged, merged, NoEvidence, CancellationToken.None);

        Assert.NotEqual(head, merged);
        Assert.Contains("branch result cached in", gate.Tests.Log, StringComparison.Ordinal);
        Assert.Contains("reused the cached result", next.Tests.Log, StringComparison.Ordinal);
        Assert.Single(next.Tests.Log.Split('\n'), l => l.StartsWith("== gate-", StringComparison.Ordinal) && l.Contains("echo built", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Base_result_without_counted_tests_is_not_cached()
    {
        using var repo = await TestRepo.CreateAsync();
        using var cache = new TempFolder();
        var commit = await repo.Git.GetCommitAsync("main");
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo ok", Test = "echo no trx" } };
        var collector = new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { BaseCacheFolder = cache.Path };

        await collector.CollectAsync("001", commit, commit, NoEvidence, CancellationToken.None);
        var again = await collector.CollectAsync("001", commit, commit, NoEvidence, CancellationToken.None);

        Assert.Empty(Directory.GetFiles(cache.Path));
        Assert.DoesNotContain("reused the cached result", again.Tests.Log, StringComparison.Ordinal);
    }

    [Fact]
    public void Cache_key_changes_with_every_input()
    {
        var key = GateFactsCollector.BaseCacheKey("abc", "build", "test", "1");

        Assert.Equal(key, GateFactsCollector.BaseCacheKey(" abc ", "build ", " test", "1"));
        Assert.NotEqual(key, GateFactsCollector.BaseCacheKey("abd", "build", "test", "1"));
        Assert.NotEqual(key, GateFactsCollector.BaseCacheKey("abc", "build2", "test", "1"));
        Assert.NotEqual(key, GateFactsCollector.BaseCacheKey("abc", "build", "test2", "1"));
        Assert.NotEqual(key, GateFactsCollector.BaseCacheKey("abc", "build", "test", "2"));
        Assert.Matches("^[0-9a-f]{32}$", key);
    }

    [Fact]
    public void Test_key_tells_a_run_with_end_to_end_classes_from_one_without()
    {
        var without = new TestPlan(true, ["tests/A.Tests/A.Tests.csproj"], "affected");
        var with = without with { UnfilteredTestProjects = ["tests/A.Tests/A.Tests.csproj"] };

        Assert.NotEqual(GateFactsCollector.TestKeyFor("dotnet test", without), GateFactsCollector.TestKeyFor("dotnet test", with));
        Assert.EndsWith("#e2e", GateFactsCollector.TestKeyFor("dotnet test", with), StringComparison.Ordinal);
        Assert.Equal("dotnet test #affected: tests/A.Tests/A.Tests.csproj", GateFactsCollector.TestKeyFor("dotnet test", without));
    }

    [Fact]
    public void Cache_key_is_the_v4_text_so_a_v3_entry_is_never_used()
    {
        static string Key(string version) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{version}\nabc\nbuild\ntest\n1")))[..32];

        var key = GateFactsCollector.BaseCacheKey("abc", "build", "test", "1");

        Assert.Equal(Key("gate-base/v4"), key);
        Assert.NotEqual(Key("gate-base/v3"), key);
    }

    private static string FailedTrx(int total, params string[] failed) => Trx(total, 0, failed.Length).Replace(
        "</TestRun>",
        $"<Results>{string.Concat(failed.Select(n => $"<UnitTestResult testName=\"{n}\" outcome=\"Failed\" />"))}</Results></TestRun>",
        StringComparison.Ordinal);

    [Fact]
    public async Task A_base_whose_tests_fail_is_reported_as_red_with_the_count_and_names_while_the_branch_comparison_still_works()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(FailedTrx(5, "A.Red1", "A.Red2")));
        var baseCommit = await repo.Git.GetCommitAsync("main");
        await repo.GitAsync("checkout", "-q", "-b", "work", "main");
        repo.Write("result.trx", FailedTrx(6, "A.Red1", "A.Red2"));
        var head = await repo.Git.CommitAllAsync(repo.Root, "change");
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test" } };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head!, NoEvidence, CancellationToken.None);

        var red = Assert.IsType<BaseRedFact>(input.Tests.BaseRed);
        Assert.Equal(baseCommit, red.Commit);
        Assert.Equal(2, red.Count);
        Assert.Equal(["A.Red1", "A.Red2"], red.Names);
        Assert.Contains("the base is red: 2 tests", input.Tests.Log, StringComparison.Ordinal);
        // The comparison of the branch with the base works as before: the same two failures are the base's, not the branch's.
        Assert.Equal(["A.Red1", "A.Red2"], input.Tests.FailedTestsBefore!);
        Assert.Equal(5, input.Tests.TestCountBefore);
        Assert.Equal(6, input.Tests.TestCountAfter);
        var decision = MergeGate.Evaluate(input, config);
        Assert.Contains(decision.Warnings, w => w.RuleId == "baseRed");
    }

    /// <summary>The fake dotnet that also fails when result.trx names a failed test, and appends each call (folder and arguments) to a log.</summary>
    internal static string LoggingDotnet(string logFile) => FakeDotnet + "\n"
        + $"echo %CD% %* >> \"{logFile}\"\n"
        + "findstr /c:\"Failed\" \"%CD%\\result.trx\" >nul && exit /b 1\n";

    private static async Task<(string Base, string Head)> BaseAndHeadAsync(TestRepo repo, string headTrx)
    {
        var baseCommit = await repo.Git.GetCommitAsync("main");
        await repo.GitAsync("checkout", "-q", "-b", "work", "main");
        repo.Write("result.trx", headTrx);
        var head = await repo.Git.CommitAllAsync(repo.Root, "change");
        return (baseCommit, head!);
    }

    private static AutopilotConfig DotnetConfig(string scope = "full") =>
        new() { Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test" }, Gate = new GateConfig { Scope = scope } };

    [Fact]
    public async Task A_failed_branch_run_runs_only_the_failing_tests_on_the_base_and_keeps_the_new_and_old_split()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var logs = new TempFolder();
        var callLog = Path.Combine(logs.Path, "calls.log");
        using var fake = new FakeDotnetOnPath(LoggingDotnet(callLog));
        using var repo = await TestRepo.CreateAsync(Files(FailedTrx(5, "A.Old")));
        using var cache = new TempFolder();
        var (baseCommit, head) = await BaseAndHeadAsync(repo, FailedTrx(7, "A.Old", "A.New").Replace("notExecuted=\"0\"", "notExecuted=\"3\"", StringComparison.Ordinal));
        var config = DotnetConfig();

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { BaseCacheFolder = cache.Path, ToolVersion = "1" }
            .CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        // The branch has skipped tests, but the filtered base gives no skip count: no false tests.skips finding.
        Assert.Equal(0, input.Tests.SkipsAdded);
        Assert.DoesNotContain(MergeGate.Evaluate(input, config).Findings, f => f.RuleId == "tests.skips");
        // The base ran with a filter that names only the failing tests, never the full projects.
        var baseCalls = File.ReadAllLines(callLog).Where(l => l.Contains("@gate-base", StringComparison.Ordinal)).ToList();
        var baseTest = Assert.Single(baseCalls);
        Assert.Contains("--filter", baseTest, StringComparison.Ordinal);
        Assert.Contains("FullyQualifiedName~A.Old", baseTest, StringComparison.Ordinal);
        Assert.Contains("FullyQualifiedName~A.New", baseTest, StringComparison.Ordinal);
        Assert.Contains("ran only the failing tests", input.Tests.Log, StringComparison.Ordinal);
        // New and pre-existing failures are still told apart; the verdict rejects only the new one.
        var split = MergeGate.SplitFailures(input.Tests)!;
        Assert.Equal(["A.New"], split.New);
        Assert.Equal(["A.Old"], split.OnBase);
        Assert.Contains(MergeGate.Evaluate(input, config).Findings, f => f.RuleId == "tests.pass" && f.Message.Contains("A.New", StringComparison.Ordinal));
        // The filtered run is no full base result: no counts, no tests.count drop finding, nothing cached for the base tree.
        Assert.False(input.Tests.TestCountsKnown);
        Assert.DoesNotContain(MergeGate.Evaluate(input, config).Findings, f => f.RuleId == "tests.count");
        Assert.False(File.Exists(Path.Combine(cache.Path, GateFactsCollector.BaseCacheKey(await repo.Git.GetTreeAsync(baseCommit), "echo built", "dotnet test", "1") + ".json")));
    }

    [Fact]
    public async Task A_failed_branch_run_whose_failures_all_fail_on_the_base_too_still_runs_the_full_base()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var logs = new TempFolder();
        var callLog = Path.Combine(logs.Path, "calls.log");
        using var fake = new FakeDotnetOnPath(LoggingDotnet(callLog));
        using var repo = await TestRepo.CreateAsync(Files(FailedTrx(5, "A.Old")));
        var (baseCommit, head) = await BaseAndHeadAsync(repo, FailedTrx(6, "A.Old"));
        var config = DotnetConfig();

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        // The filtered run first, then the full base (a call without a filter), as before the change.
        var baseCalls = File.ReadAllLines(callLog).Where(l => l.Contains("@gate-base", StringComparison.Ordinal)).ToList();
        Assert.Contains(baseCalls, l => l.Contains("--filter", StringComparison.Ordinal));
        Assert.Contains(baseCalls, l => !l.Contains("--filter", StringComparison.Ordinal));
        Assert.True(input.Tests.TestCountsKnown, input.Tests.Log);
        Assert.Equal(5, input.Tests.TestCountBefore);
        Assert.Equal(6, input.Tests.TestCountAfter);
        Assert.Equal(["A.Old"], MergeGate.SplitFailures(input.Tests)!.OnBase);
        Assert.DoesNotContain(MergeGate.Evaluate(input, config).Findings, f => f.RuleId.StartsWith("tests.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_passing_branch_run_runs_the_full_base_and_a_cached_base_runs_no_base_tests_after_a_failed_branch_run()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var logs = new TempFolder();
        var callLog = Path.Combine(logs.Path, "calls.log");
        using var fake = new FakeDotnetOnPath(LoggingDotnet(callLog));
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        using var cache = new TempFolder();
        var (baseCommit, head) = await BaseAndHeadAsync(repo, Trx(5, 1));
        var collector = new GateFactsCollector(repo.Git, DotnetConfig(), repo.WorktreeRoot) { BaseCacheFolder = cache.Path, ToolVersion = "1" };

        var passing = await collector.CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        var baseCall = Assert.Single(File.ReadAllLines(callLog), l => l.Contains("@gate-base", StringComparison.Ordinal));
        Assert.DoesNotContain("--filter", baseCall, StringComparison.Ordinal);
        Assert.True(passing.Tests.TestCountsKnown);
        Assert.Equal(3, passing.Tests.TestCountBefore);
        Assert.Equal(5, passing.Tests.TestCountAfter);
        Assert.Equal(1, passing.Tests.SkipsAdded);

        // A second branch with a failed test, same base: the cached base result is used and no base test runs.
        File.Delete(callLog);
        await repo.GitAsync("checkout", "-q", "-b", "work2", "main");
        repo.Write("result.trx", FailedTrx(4, "A.New"));
        var head2 = (await repo.Git.CommitAllAsync(repo.Root, "change 2"))!;

        var failing = await collector.CollectAsync("002", baseCommit, head2, NoEvidence, CancellationToken.None);

        Assert.DoesNotContain(File.ReadAllLines(callLog), l => l.Contains("@gate-base", StringComparison.Ordinal));
        Assert.Contains("reused the cached result", failing.Tests.Log, StringComparison.Ordinal);
        Assert.True(failing.Tests.TestCountsKnown);
        Assert.Equal(["A.New"], MergeGate.SplitFailures(failing.Tests)!.New);
    }

    [Fact]
    public async Task A_green_base_has_no_red_fact()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        var baseCommit = await repo.Git.GetCommitAsync("main");
        await repo.GitAsync("checkout", "-q", "-b", "work", "main");
        repo.Write("result.trx", Trx(4, 0));
        var head = await repo.Git.CommitAllAsync(repo.Root, "change");
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test" } };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head!, NoEvidence, CancellationToken.None);

        Assert.Null(input.Tests.BaseRed);
        Assert.DoesNotContain("the base is red", input.Tests.Log, StringComparison.Ordinal);
    }

    private static string NamedTrx(params string[] names) => Trx(names.Length, 0).Replace(
        "</TestRun>",
        $"<Results>{string.Concat(names.Select(n => $"<UnitTestResult testName=\"{n}\" outcome=\"Passed\" />"))}</Results></TestRun>",
        StringComparison.Ordinal);

    [Fact]
    public async Task Added_and_removed_tests_come_from_base_and_branch_names_also_from_the_cache_and_are_unknown_without_them()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(NamedTrx("A.Kept", "A.Gone")));
        using var cache = new TempFolder();
        var baseCommit = await repo.Git.GetCommitAsync("main");
        await repo.GitAsync("checkout", "-q", "-b", "work", "main");
        repo.Write("result.trx", NamedTrx("A.Kept", "A.New"));
        await repo.Git.CommitAllAsync(repo.Root, "change");
        var head = await repo.Git.GetCommitAsync("work");
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test" } };
        var collector = new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { BaseCacheFolder = cache.Path, ToolVersion = "1" };

        var first = await collector.CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);
        var cached = await collector.CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        Assert.Contains("reused the cached result", cached.Tests.Log, StringComparison.Ordinal);
        foreach (var input in new[] { first, cached })
        {
            Assert.Equal(["A.New"], input.Tests.AddedTests!);
            Assert.Equal(["A.Gone"], input.Tests.RemovedTests!);
        }

        // An entry without names, as one written for a report that carries none.
        var file = Path.Combine(cache.Path, GateFactsCollector.BaseCacheKey(await repo.Git.GetTreeAsync(baseCommit), "echo built", "dotnet test", "1") + ".json");
        var entry = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        // The failed names are stored and read back.
        Assert.Empty(entry["failedNames"]!.AsArray());
        entry["failedNames"] = new System.Text.Json.Nodes.JsonArray("A.Kept");
        File.WriteAllText(file, entry.ToJsonString());
        var failing = await collector.CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);
        Assert.Equal(["A.Kept"], failing.Tests.FailedTestsBefore!);

        Assert.True(entry.Remove("testNames"));
        Assert.True(entry.Remove("failedNames"));
        File.WriteAllText(file, entry.ToJsonString());

        var unnamed = await collector.CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        Assert.Contains("reused the cached result", unnamed.Tests.Log, StringComparison.Ordinal);
        Assert.Null(unnamed.Tests.AddedTests);
        Assert.Null(unnamed.Tests.RemovedTests);
        Assert.Null(unnamed.Tests.FailedTestsBefore);
        var table = Autopilot.Core.Local.GateReport.Create(unnamed, MergeGate.Evaluate(unnamed, config), config).FactsTable();
        Assert.Contains("| Tests added | unknown |", table);
        Assert.Contains("| Tests removed | unknown |", table);
    }

    [Fact]
    public async Task Affected_scope_collects_test_names_on_both_sides()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var fake = new FakeDotnetOnPath();
        var files = TwoProjectFiles();
        files["result.trx"] = NamedTrx("A.One");
        using var repo = await TestRepo.CreateAsync(files);
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("src/Lib/a.cs", "class A { int x; }\n");
        var head = await repo.Git.CommitAllAsync(repo.Root, "change lib");
        var config = new AutopilotConfig
        {
            Gate = new GateConfig { Scope = "affected" },
            Commands = new CommandsConfig { Build = "echo ok", Test = "dotnet test" },
        };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head!, NoEvidence, CancellationToken.None);

        Assert.Contains("gate scope: affected", input.Tests.Log, StringComparison.Ordinal);
        Assert.Equal(["A.One"], input.Tests.TestNamesBefore!);
        Assert.Equal(["A.One"], input.Tests.TestNamesAfter!);
        Assert.Empty(input.Tests.AddedTests!);
        Assert.Empty(input.Tests.RemovedTests!);
    }

    // Issue 913: the narrow scope reuses the passing head result of the same commit, under the key of the head's plan.
    [Fact]
    public async Task Scope_affected_reuses_the_passing_head_result_of_the_same_commit_but_not_after_a_failure_or_a_changed_plan_or_tool_version()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var fake = new FakeDotnetOnPath();
        var files = TwoProjectFiles();
        files["result.trx"] = NamedTrx("A.One", "A.Two");
        using var repo = await TestRepo.CreateAsync(files);
        using var cache = new TempFolder();
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("src/Lib/a.cs", "class A { int x; }\n");
        var head = (await repo.Git.CommitAllAsync(repo.Root, "change lib"))!;
        var builds = cache.Combine("builds.txt");
        AutopilotConfig Config(params AlwaysRunTest[] always) => new()
        {
            Gate = new GateConfig { Scope = "affected", AlwaysRunTests = always },
            Commands = new CommandsConfig { Build = $"echo x>> \"{builds}\"", Test = "dotnet test" },
        };
        GateFactsCollector Collector(AutopilotConfig c, string version = "1") =>
            new(repo.Git, c, repo.WorktreeRoot) { BaseCacheFolder = cache.Combine("gate-base"), ToolVersion = version };
        int Builds() => File.ReadAllLines(builds).Length;
        bool HeadReused(GateInput i) => i.Tests.Log.Split('\n').Any(l => l.StartsWith("== gate-head", StringComparison.Ordinal) && l.Contains("reused the cached result", StringComparison.Ordinal));

        var first = await Collector(Config()).CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);
        var afterFirst = Builds();
        var headFile = Directory.GetFiles(cache.Combine("gate-base"), "*.json").Single(f => File.ReadAllText(f).Contains(head, StringComparison.Ordinal));
        File.WriteAllText(headFile, File.ReadAllText(headFile).Replace("\"flakyTests\": null", "\"flakyTests\": [\"A.Flaky\"]", StringComparison.Ordinal));
        Assert.Contains("A.Flaky", File.ReadAllText(headFile), StringComparison.Ordinal);
        Assert.False(HeadReused(first));

        // Same head, same plan: no build, no test; names, counts and the plan's information are those of the first run, the flaky test is restored.
        var second = await Collector(Config()).CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);
        Assert.True(HeadReused(second), second.Tests.Log);
        Assert.Equal(afterFirst, Builds());
        Assert.Equal(first.Tests.TestNamesAfter, second.Tests.TestNamesAfter);
        Assert.Equal(first.Tests.TestCountAfter, second.Tests.TestCountAfter);
        Assert.Equal(["A.Flaky"], second.Tests.FlakyTests);
        Assert.Contains("gate scope: affected", second.Tests.Log, StringComparison.Ordinal);

        // A different tool version or a different plan is another key: the head is run again.
        await Collector(Config(), "2").CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);
        Assert.True(Builds() > afterFirst);
        var afterVersion = Builds();
        var otherPlan = await Collector(Config(new AlwaysRunTest { Project = "tests/OtherTests/OtherTests.csproj", Filter = "FullyQualifiedName~X" }))
            .CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);
        Assert.False(HeadReused(otherPlan));
        Assert.True(Builds() > afterVersion);

        // A failed head result is run again.
        File.WriteAllText(headFile, File.ReadAllText(headFile).Replace("\"testsSucceeded\": true", "\"testsSucceeded\": false", StringComparison.Ordinal));
        var beforeFailed = Builds();
        var rerun = await Collector(Config()).CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);
        Assert.False(HeadReused(rerun));
        Assert.True(Builds() > beforeFailed);
    }

    private static string Slow => OperatingSystem.IsWindows() ? "ping -n 30 127.0.0.1 > nul" : "sleep 30";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_build_or_test_command_that_times_out_stops_the_gate_as_an_infrastructure_error(bool testTimesOut)
    {
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        using var cache = new TempFolder();
        var commit = await repo.Git.GetCommitAsync("main");
        var config = new AutopilotConfig
        {
            Commands = new CommandsConfig { Build = testTimesOut ? "echo built" : Slow, Test = testTimesOut ? Slow : "echo tested" },
        };
        var collector = new GateFactsCollector(repo.Git, config, repo.WorktreeRoot)
        {
            BaseCacheFolder = cache.Path,
            CommandTimeoutOverride = TimeSpan.FromSeconds(2),
        };

        var ex = await Assert.ThrowsAsync<GateTimedOutException>(() => collector.CollectAsync("001", commit, commit, NoEvidence, CancellationToken.None));

        Assert.Contains("The gate timed out after", ex.Message, StringComparison.Ordinal);
        Assert.Contains("timed out", ex.Log, StringComparison.Ordinal);
        // The pool treats it like any infrastructure error: the task stays queued, no retry is used.
        var failure = Autopilot.Core.Pool.AgentFailure.Describe(ex.Message);
        Assert.True(failure.Environment);
        Assert.StartsWith("The gate timed out after", failure.Reason, StringComparison.Ordinal);
        Assert.Equal(Autopilot.Core.Config.StepFailureKind.Network,
            Autopilot.Core.Pool.StepFailures.Classify(new Autopilot.Core.Pipeline.ImplementResult("001", Autopilot.Core.Pipeline.ImplementOutcome.Failed, ex.Message)));
        // A timed out run is never kept as a base result.
        Assert.Empty(Directory.GetFiles(cache.Path));
        Assert.Empty(Directory.GetDirectories(repo.WorktreeRoot));
    }

    [Fact]
    public async Task The_command_timeout_comes_from_the_gate_config_and_defaults_to_30_minutes()
    {
        using var repo = await TestRepo.CreateAsync(Files(Trx(1, 0)));
        var defaults = new GateFactsCollector(repo.Git, new AutopilotConfig(), repo.WorktreeRoot);
        var configured = new GateFactsCollector(repo.Git, new AutopilotConfig { Gate = new GateConfig { CommandTimeoutMinutes = 75 } }, repo.WorktreeRoot);
        var overridden = new GateFactsCollector(repo.Git, new AutopilotConfig { Gate = new GateConfig { CommandTimeoutMinutes = 75 } }, repo.WorktreeRoot)
        {
            CommandTimeoutOverride = TimeSpan.FromMinutes(5),
        };

        Assert.Equal(TimeSpan.FromMinutes(30), defaults.CommandTimeout);
        Assert.Equal(TimeSpan.FromMinutes(75), configured.CommandTimeout);
        Assert.Equal(TimeSpan.FromMinutes(5), overridden.CommandTimeout);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-1, true)]
    [InlineData(1, false)]
    [InlineData(3, false)]
    public void Gate_max_concurrent_test_steps_must_be_at_least_1(int steps, bool invalid)
    {
        var problems = ConfigLoader.Validate(new AutopilotConfig { Gate = new GateConfig { MaxConcurrentTestSteps = steps } });

        Assert.Equal(invalid, problems.Any(p => p.StartsWith($"gate.maxConcurrentTestSteps is {steps}.", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-5, true)]
    [InlineData(1441, true)]
    [InlineData(1, false)]
    [InlineData(1440, false)]
    public void Gate_command_timeout_minutes_must_be_between_1_and_1440(int minutes, bool invalid)
    {
        var problems = ConfigLoader.Validate(new AutopilotConfig { Gate = new GateConfig { CommandTimeoutMinutes = minutes } });

        Assert.Equal(invalid, problems.Any(p => p.StartsWith($"gate.commandTimeoutMinutes is {minutes}.", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Summary_text_without_trx_leaves_the_counts_unknown()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            ["summary.txt"] = "Passed!  - Failed: 0, Passed: 3, Skipped: 0, Total: 3\n",
        });
        var commit = await repo.Git.GetCommitAsync("main");
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo ok", Test = Shell.PrintFile("summary.txt") } };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", commit, commit, NoEvidence, CancellationToken.None);

        Assert.True(input.Tests.TestsSucceeded);
        Assert.False(input.Tests.TestCountsKnown);
        Assert.Equal(0, input.Tests.TestCountBefore);
        Assert.Contains("could not be counted", input.Tests.Log);
        var decision = MergeGate.Evaluate(input, config);
        Assert.DoesNotContain("tests.count", decision.Findings.Select(f => f.RuleId));
        Assert.Contains("tests.count", decision.Warnings.Select(f => f.RuleId));
    }

    [Fact]
    public async Task Junit_report_written_by_a_non_dotnet_test_command_is_counted()
    {
        // The committed junit.xml is stale (1 test); the test command writes the real one (3 tests).
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            ["junit.xml"] = "<testsuites><testsuite tests=\"1\"><testcase name=\"old\"/></testsuite></testsuites>",
            ["fresh.template"] = JunitThree,
        });
        var commit = await repo.Git.GetCommitAsync("main");
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo ok", Test = Shell.PrintFile("fresh.template") + " > junit.xml" } };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", commit, commit, NoEvidence, CancellationToken.None);

        Assert.True(input.Tests.TestCountsKnown, input.Tests.Log);
        Assert.Equal(3, input.Tests.TestCountAfter);
        Assert.Equal(3, input.Tests.TestCountBefore);
    }

    private static string JestJunit(params string[] tests) =>
        $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><testsuites name=\"jest tests\" tests=\"{tests.Length}\" failures=\"0\"><testsuite name=\"cart\" tests=\"{tests.Length}\">"
        + string.Concat(tests.Select(t => $"<testcase classname=\"cart {t}\" name=\"cart {t}\" time=\"0.01\"/>")) + "</testsuite></testsuites>";

    [Fact]
    public async Task A_test_removed_on_the_branch_trips_the_count_rule_on_a_full_jest_junit_run()
    {
        // A full (not diff-scoped) Jest run that writes a JUnit report: the base has four tests, the branch three.
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            ["jest.template"] = JestJunit("adds an item", "removes an item", "empties the cart", "totals the prices"),
        });
        var main = await repo.Git.GetCommitAsync("main");
        var config = new AutopilotConfig
        {
            Commands = new CommandsConfig { Build = "echo ok", Test = Shell.PrintFile("jest.template") + " > junit.xml && echo npx jest --ci --reporters=jest-junit" },
        };
        await repo.GitAsync("checkout", "-q", "-b", "task-b");
        repo.Write("jest.template", JestJunit("adds an item", "removes an item", "empties the cart"));
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "b");

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot)
            .CollectAsync("001", main, await repo.Git.GetCommitAsync("task-b"), NoEvidence, CancellationToken.None);
        var decision = MergeGate.Evaluate(input, config);

        Assert.True(input.Tests.TestCountsKnown, input.Tests.Log);
        Assert.Null(input.Tests.CountsNotComparable);
        Assert.Equal(4, input.Tests.TestCountBefore);
        Assert.Equal(3, input.Tests.TestCountAfter);
        Assert.Equal(["cart totals the prices.cart totals the prices"], input.Tests.RemovedTests);
        var finding = Assert.Single(decision.Findings, f => f.RuleId == "tests.count");
        Assert.Contains("dropped from 4 to 3", finding.Message, StringComparison.Ordinal);
    }

    private static string JunitOf(int count) =>
        "<testsuites><testsuite tests=\"" + count + "\">" + string.Concat(Enumerable.Range(1, count).Select(i => $"<testcase name=\"t{i}\"/>")) + "</testsuite></testsuites>";

    [Theory]
    [InlineData("", true)]
    [InlineData(" && echo nx affected --base=origin/main -t test", false)]
    public async Task A_test_command_scoped_by_the_diff_is_not_compared_with_a_base_result_of_another_project_set(string suffix, bool rejected)
    {
        // Task A changes a shared library: its run tests 10 tests and its head result is stored as the base of the next task.
        // Task B changes one app: the same command tests 3 tests. With a diff-dependent command the 10 is not a base for the 3.
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["fresh.template"] = JunitOf(10) });
        var main = await repo.Git.GetCommitAsync("main");
        using var cache = new TempFolder();
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo ok", Test = Shell.PrintFile("fresh.template") + " > junit.xml" + suffix } };
        var collector = new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { BaseCacheFolder = cache.Path };

        await repo.GitAsync("checkout", "-q", "-b", "task-a");
        repo.Write("src/lib.cs", "class Lib {}\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "a");
        await collector.CollectAsync("001", main, await repo.Git.GetCommitAsync("task-a"), NoEvidence, CancellationToken.None);
        await repo.GitAsync("checkout", "-q", "main");
        await repo.GitAsync("-c", "user.name=t", "-c", "user.email=t@t", "merge", "-q", "--no-ff", "-m", "merge a", "task-a");
        var merged = await repo.Git.GetCommitAsync("main");

        await repo.GitAsync("checkout", "-q", "-b", "task-b");
        repo.Write("fresh.template", JunitOf(3));
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "b");
        var input = await collector.CollectAsync("002", merged, await repo.Git.GetCommitAsync("task-b"), NoEvidence, CancellationToken.None);
        var decision = MergeGate.Evaluate(input, config);

        Assert.Equal(rejected, decision.Findings.Any(f => f.RuleId == "tests.count"));
        if (!rejected)
        {
            Assert.DoesNotContain("reused the cached result", input.Tests.Log, StringComparison.Ordinal);
            Assert.Equal(3, input.Tests.TestCountAfter);
            Assert.Contains(decision.Warnings, f => f.RuleId == "tests.count" && f.Message.Contains("not compared", StringComparison.Ordinal));
        }
    }

    private static string JunitOfProject(string project, int count) =>
        $"<testsuites project=\"{project}\"><testsuite>" + string.Concat(Enumerable.Range(1, count).Select(i => $"<testcase name=\"t{i}\"/>")) + "</testsuite></testsuites>";

    [Theory]
    [InlineData(2, 3, "app-c", 4, true)]   // a test removed in app-a, which both runs tested: caught
    [InlineData(3, 3, "app-c", 1, false)]  // app-a unchanged; the branch tested app-c instead of lib-b: not rejected
    public async Task A_diff_scoped_test_command_is_compared_in_the_projects_both_runs_tested(int appAOnBranch, int appAOnBase, string otherProject, int otherCount, bool rejected)
    {
        // The base ran app-a (3 tests) and lib-b (10). The branch ran app-a and another project: only app-a is in both runs.
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            ["a.template"] = JunitOfProject("app-a", appAOnBase),
            ["b.template"] = JunitOfProject("lib-b", 10),
        });
        var main = await repo.Git.GetCommitAsync("main");
        var test = Shell.PrintFile("a.template") + " > junit-a.xml && " + Shell.PrintFile("b.template") + " > junit-b.xml && echo nx affected --base=origin/main -t test";
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo ok", Test = test } };
        await repo.GitAsync("checkout", "-q", "-b", "task-b");
        repo.Write("a.template", JunitOfProject("app-a", appAOnBranch));
        repo.Write("b.template", JunitOfProject(otherProject, otherCount));
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "b");

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot)
            .CollectAsync("001", main, await repo.Git.GetCommitAsync("task-b"), NoEvidence, CancellationToken.None);
        var decision = MergeGate.Evaluate(input, config);

        Assert.Equal(["app-a"], input.Tests.CountedProjects);
        Assert.Null(input.Tests.CountsNotComparable);
        Assert.Equal(appAOnBase, input.Tests.TestCountBefore);
        Assert.Equal(appAOnBranch, input.Tests.TestCountAfter);
        Assert.Equal(rejected, decision.Findings.Any(f => f.RuleId == "tests.count"));
        Assert.DoesNotContain(decision.Warnings, f => f.RuleId == "tests.count");
    }

    [Theory]
    [InlineData("npx nx affected --base=origin/main -t test --parallel=3", true)]
    [InlineData("npx nx run-many -t test --affected", true)]
    [InlineData("turbo run test --filter=...[origin/main]", true)]
    [InlineData("npx jest --changedSince=origin/main", true)]
    [InlineData("npx nx run-many -t test --all", false)]
    [InlineData("turbo run test", false)]
    [InlineData("dotnet test", false)]
    public void A_test_command_that_picks_its_projects_from_the_diff_is_recognised(string command, bool expected) =>
        Assert.Equal(expected, GateFactsCollector.IsDiffDependent(command));

    private const string JunitThree = "<testsuites><testsuite tests=\"3\"><testcase name=\"a\"/><testcase name=\"b\"><skipped/></testcase><testcase name=\"c\"/></testsuite></testsuites>";

    [Fact]
    public async Task Committed_report_that_the_test_command_does_not_rewrite_is_ignored()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["junit.xml"] = JunitThree });
        var commit = await repo.Git.GetCommitAsync("main");
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo ok", Test = "echo ok" } };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", commit, commit, NoEvidence, CancellationToken.None);

        Assert.False(input.Tests.TestCountsKnown, input.Tests.Log);
    }

    [Fact]
    public async Task Jest_json_report_found_through_the_collector_is_counted()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            ["jest.template"] = "{\"numTotalTests\":7,\"numFailedTests\":1,\"numPendingTests\":2,\"numTodoTests\":1}",
        });
        var commit = await repo.Git.GetCommitAsync("main");
        var config = new AutopilotConfig
        {
            Commands = new CommandsConfig { Build = "echo ok", Test = Shell.PrintFile("jest.template") + " > jest-out.json" },
            Gate = new GateConfig { TestReport = new TestReportConfig { Kind = TestReportKinds.JestJson, Path = "jest-out.json" } },
        };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", commit, commit, NoEvidence, CancellationToken.None);

        Assert.True(input.Tests.TestCountsKnown, input.Tests.Log);
        Assert.Equal(7, input.Tests.TestCountAfter);
        Assert.Equal(7, input.Tests.TestCountBefore);
        Assert.Contains("test report (jest-json)", input.Tests.Log);
    }

    [Fact]
    public async Task Dotnet_test_with_a_report_path_reads_that_report_instead_of_the_harness_trx()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            ["result.trx"] = Trx(3, 0),
            ["two.template"] = "<testsuite tests=\"2\"><testcase name=\"a\"/><testcase name=\"b\"/></testsuite>",
        });
        var commit = await repo.Git.GetCommitAsync("main");
        var config = new AutopilotConfig
        {
            Commands = new CommandsConfig { Build = "echo ok", Test = "dotnet test" },
            Gate = new GateConfig { TestReport = new TestReportConfig { Kind = TestReportKinds.Junit, Path = "out.xml" } },
        };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", commit, commit, NoEvidence, CancellationToken.None);

        Assert.True(input.Tests.TestsSucceeded, input.Tests.Log);
        Assert.True(input.Tests.TestCountsKnown, input.Tests.Log);
        Assert.Equal(2, input.Tests.TestCountAfter);
    }

    [Fact]
    public async Task Failed_build_skips_tests()
    {
        using var repo = await TestRepo.CreateAsync();
        var commit = await repo.Git.GetCommitAsync("main");
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "exit 3", Test = "echo should not run" } };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", commit, commit, NoEvidence, CancellationToken.None);

        Assert.False(input.Tests.BuildSucceeded);
        Assert.False(input.Tests.TestsSucceeded);
        Assert.False(input.Tests.TestCountsKnown);
        Assert.Equal(0, input.Tests.TestCountAfter);
        Assert.DoesNotContain("should not run", input.Tests.Log);
        Assert.Contains("exit code 3", input.Tests.Log);
    }

    [Fact]
    public async Task Skips_added_never_goes_below_zero()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(4, 2)));
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("result.trx", Trx(4, 0, failed: 1));
        var head = await repo.Git.CommitAllAsync(repo.Root, "unskip");
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo ok", Test = "dotnet test" } };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head!, NoEvidence, CancellationToken.None);

        Assert.True(input.Tests.TestCountsKnown, input.Tests.Log);
        Assert.Equal(0, input.Tests.SkipsAdded);
        Assert.Equal(4, input.Tests.TestCountBefore);
        Assert.Equal(4, input.Tests.TestCountAfter);
    }

    internal static Dictionary<string, string> TwoProjectFiles() => new()
    {
        ["result.trx"] = Trx(3, 0),
        ["src/Lib/Lib.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\" />",
        ["src/Lib/a.cs"] = "class A {}\n",
        ["src/Other/Other.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\" />",
        ["tests/LibTests/LibTests.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"1\" /><ProjectReference Include=\"..\\..\\src\\Lib\\Lib.csproj\" /></ItemGroup></Project>",
        ["tests/OtherTests/OtherTests.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"1\" /><ProjectReference Include=\"..\\..\\src\\Other\\Other.csproj\" /></ItemGroup></Project>",
    };

    [Fact]
    public async Task Affected_scope_runs_only_the_test_projects_of_the_changed_project_on_both_sides()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(TwoProjectFiles());
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("src/Lib/a.cs", "class A { int x; }\n");
        var head = await repo.Git.CommitAllAsync(repo.Root, "change lib");
        var config = new AutopilotConfig
        {
            Gate = new GateConfig { Scope = "affected" },
            Commands = new CommandsConfig { Build = "echo ok", Test = "dotnet test \"Autopilot.slnx\"" },
        };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head!, NoEvidence, CancellationToken.None);

        Assert.True(input.Tests.TestsSucceeded, input.Tests.Log);
        Assert.True(input.Tests.TestCountsKnown, input.Tests.Log);
        // One project ran on each side (the fake gives 3 tests per run), so the counts are comparable.
        Assert.Equal(3, input.Tests.TestCountBefore);
        Assert.Equal(3, input.Tests.TestCountAfter);
        Assert.Contains("gate scope: affected (1 of 2 test projects: tests/LibTests/LibTests.csproj)", input.Tests.Log);
        Assert.Contains("\"tests/LibTests/LibTests.csproj\" --filter \"Category!=E2E\" --no-build", input.Tests.Log);
        Assert.DoesNotContain("OtherTests.csproj\"", input.Tests.Log);
    }

    [Fact]
    public async Task Always_run_tests_join_an_affected_plan_and_the_slice_check_plan_with_their_filter()
    {
        using var repo = await TestRepo.CreateAsync(TwoProjectFiles());
        const string other = "tests/OtherTests/OtherTests.csproj";
        const string filter = "FullyQualifiedName~Conventions";
        var always = new[] { new AlwaysRunTest { Project = other, Filter = filter } };
        AutopilotConfig Config(IReadOnlyList<AlwaysRunTest> entries) => new()
        {
            Gate = new GateConfig { Scope = "affected", AlwaysRunTests = entries },
            Commands = new CommandsConfig { Build = "echo ok", Test = "dotnet test \"Autopilot.slnx\"" },
        };

        var libOnly = new[] { new FileChange("src/Lib/a.cs", FileChangeKind.Modified, 1, 0) };
        var plan = new GateFactsCollector(repo.Git, Config(always), repo.WorktreeRoot).PlanForCheck(repo.Root, libOnly);

        Assert.Equal(["tests/LibTests/LibTests.csproj", other], plan.TestProjects);
        Assert.Equal(filter, plan.TestFilters[other]);
        Assert.Contains("always-run tests", plan.Description, StringComparison.Ordinal);
        Assert.Contains($"--filter \"({filter})&Category!=E2E\"", GateFactsCollector.AffectedTestCommand("dotnet test \"Autopilot.slnx\"", other, classFilter: plan.TestFilters[other]), StringComparison.Ordinal);

        // Already in the plan because of the change: its whole run is kept.
        var both = new[] { new FileChange("src/Other/b.cs", FileChangeKind.Modified, 1, 0) };
        var kept = new GateFactsCollector(repo.Git, Config(always), repo.WorktreeRoot).PlanForCheck(repo.Root, both);
        Assert.Equal([other], kept.TestProjects);
        Assert.Empty(kept.TestFilters);

        // Not set: the plan is as before. Docs-only stays build-only.
        Assert.Equal(["tests/LibTests/LibTests.csproj"], new GateFactsCollector(repo.Git, Config([]), repo.WorktreeRoot).PlanForCheck(repo.Root, libOnly).TestProjects);
        var docs = new GateFactsCollector(repo.Git, Config(always), repo.WorktreeRoot).PlanForCheck(repo.Root, [new FileChange("docs/a.md", FileChangeKind.Modified, 1, 0)]);
        Assert.True(docs.BuildOnly);
        Assert.Empty(docs.TestProjects);
    }

    /// <summary>The fake dotnet, except that a run with a <c>--filter</c> fails while the checkout holds conv.fail (ADR 0259).</summary>
    private const string FakeDotnetFailingFilteredRun = """
        @echo off
        set RD=
        set FLT=
        :loop
        if "%~1"=="" goto done
        if "%~1"=="--results-directory" set "RD=%~2"
        if "%~1"=="--filter" set "FLT=%~2"
        shift
        goto loop
        :done
        if "%RD%"=="" exit /b 7
        type "%CD%\result.trx" > "%RD%\r.trx"
        if defined FLT if exist "%CD%\small.trx" type "%CD%\small.trx" > "%RD%\r.trx"
        if defined FLT if exist "%CD%\conv.fail" exit /b 1
        """;

    private async Task<(IReadOnlyList<string> Lines, TestFacts Tests, GateInput Input, AutopilotConfig Config)> CollectWithAlwaysRunAsync(bool breakConvention, IReadOnlyList<AlwaysRunTest> entries)
    {
        using var fake = new FakeDotnetOnPath(FakeDotnetFailingFilteredRun);
        using var repo = await TestRepo.CreateAsync(TwoProjectFiles());
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("src/Lib/a.cs", "class A { int x; }\n");
        if (breakConvention)
        {
            repo.Write("conv.fail", "x");
            // The filtered run reports fewer tests than the full one, as the real always-run tests do.
            repo.Write("small.trx", Trx(1, 0));
        }

        var head = await repo.Git.CommitAllAsync(repo.Root, "change lib");
        var config = new AutopilotConfig
        {
            Gate = new GateConfig { AlwaysRunTests = entries },
            Commands = new CommandsConfig { Build = "echo ok", Test = "dotnet test \"Autopilot.slnx\"" },
        };
        var lines = new List<string>();
        using (GateProgress.Begin(new GateProgress(lines.Add, _ => { })))
        {
            var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head!, NoEvidence, CancellationToken.None);
            return (lines, input.Tests, input, config);
        }
    }

    [Fact]
    public async Task A_failing_always_run_entry_stops_the_head_before_the_full_test_projects_start()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var (lines, tests, input, config) = await CollectWithAlwaysRunAsync(true, [new AlwaysRunTest { Project = "tests/OtherTests/OtherTests.csproj", Filter = "FullyQualifiedName~Conventions" }]);

        Assert.False(tests.TestsSucceeded, tests.Log);
        Assert.Contains(lines, l => l.Contains("gate-head always-run test started", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("gate-head test started", StringComparison.Ordinal));
        Assert.Contains("the full test projects are not started", tests.Log, StringComparison.Ordinal);
        Assert.Single(lines, l => l.Contains("gate-head always-run stage started", StringComparison.Ordinal));
        Assert.Single(lines, l => l.Contains("gate-head always-run stage ended: failed, the round stops here", StringComparison.Ordinal));

        // The early stop counted only the always-run tests: that is no count drop (the base ran more).
        Assert.NotNull(tests.CountsNotComparable);
        Assert.True(tests.TestCountAfter < tests.TestCountBefore);
        var findings = MergeGate.Evaluate(input, config).Findings;
        Assert.DoesNotContain(findings, f => f.RuleId == "tests.count" && f.Message.Contains("dropped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_passing_always_run_entry_is_followed_by_the_full_run_and_not_counted_twice_and_an_empty_list_changes_nothing()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var (lines, tests, _, _) = await CollectWithAlwaysRunAsync(false, [new AlwaysRunTest { Project = "tests/OtherTests/OtherTests.csproj", Filter = "FullyQualifiedName~Conventions" }]);

        Assert.True(tests.TestsSucceeded, tests.Log);
        Assert.Contains(lines, l => l.Contains("gate-head always-run test started", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("gate-head test started", StringComparison.Ordinal));
        Assert.Equal(3, tests.TestCountAfter);
        Assert.Single(lines, l => l.Contains("gate-head always-run stage ended: passed", StringComparison.Ordinal));

        var (plainLines, plain, _, _) = await CollectWithAlwaysRunAsync(true, []);
        Assert.True(plain.TestsSucceeded, plain.Log);
        Assert.Contains(plainLines, l => l.Contains("gate-head test started", StringComparison.Ordinal));
        var skipped = Assert.Single(plainLines, l => l.Contains("always-run", StringComparison.Ordinal));
        Assert.Contains("stage skipped: gate.alwaysRunTests is empty", skipped, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("echo tests", "commands.test is not plain dotnet test")]
    [InlineData("dotnet test \"Autopilot.slnx\"", "gate.testReport is set")]
    public async Task The_always_run_stage_says_why_it_is_skipped_when_the_test_command_or_report_rules_it_out(string testCommand, string reason)
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(TwoProjectFiles());
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("src/Lib/a.cs", "class A { int x; }\n");
        var head = await repo.Git.CommitAllAsync(repo.Root, "change lib");
        var config = new AutopilotConfig
        {
            Gate = new GateConfig
            {
                AlwaysRunTests = [new AlwaysRunTest { Project = "tests/OtherTests/OtherTests.csproj", Filter = "FullyQualifiedName~Conventions" }],
                TestReport = reason.Contains("testReport", StringComparison.Ordinal) ? new TestReportConfig { Path = "report.xml" } : new TestReportConfig(),
            },
            Commands = new CommandsConfig { Build = "echo ok", Test = testCommand },
        };
        var lines = new List<string>();
        using var _ = GateProgress.Begin(new GateProgress(lines.Add, _ => { }));

        await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head!, NoEvidence, CancellationToken.None);

        var skipped = Assert.Single(lines, l => l.Contains("always-run", StringComparison.Ordinal));
        Assert.Contains($"stage skipped: {reason}", skipped, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("full")]
    [InlineData("affected")]
    public async Task An_always_run_entry_that_fails_on_the_base_too_does_not_stop_the_head_and_the_full_run_still_judges_it(string scope)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Every run (base and head, filtered or not) fails the same named test: the base is red on it.
        const string fake = """
            @echo off
            set RD=
            :loop
            if "%~1"=="" goto done
            if "%~1"=="--results-directory" set "RD=%~2"
            shift
            goto loop
            :done
            if "%RD%"=="" exit /b 7
            type "%CD%\result.trx" > "%RD%\r.trx"
            exit /b 1
            """;
        using var dotnet = new FakeDotnetOnPath(fake);
        var files = TwoProjectFiles();
        files["result.trx"] = FailedTrx(3, "A.Convention");
        using var repo = await TestRepo.CreateAsync(files);
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("src/Lib/a.cs", "class A { int x; }\n");
        var head = await repo.Git.CommitAllAsync(repo.Root, "change lib");
        var config = new AutopilotConfig
        {
            Gate = new GateConfig { Scope = scope, AlwaysRunTests = [new AlwaysRunTest { Project = "tests/OtherTests/OtherTests.csproj", Filter = "FullyQualifiedName~Conventions" }] },
            Commands = new CommandsConfig { Build = "echo ok", Test = "dotnet test \"Autopilot.slnx\"" },
        };
        var lines = new List<string>();
        using var _ =GateProgress.Begin(new GateProgress(lines.Add, _ => { }));

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head!, NoEvidence, CancellationToken.None);

        Assert.Contains(lines, l => l.Contains("gate-head always-run test started", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("gate-head test started", StringComparison.Ordinal));
        Assert.DoesNotContain("the full test projects are not started", input.Tests.Log, StringComparison.Ordinal);
        Assert.Null(input.Tests.CountsNotComparable);
    }

    /// <summary>
    /// A stand-in for dotnet whose "dotnet test &lt;project&gt;" leaves a marker named after the project in the checkout and
    /// passes only once the markers of both test projects are there: the two projects ran at the same time. Run one
    /// after the other, the first one finds no second marker, gives up after its guard and fails.
    /// </summary>
    private const string FakeDotnetWaitingForTheOtherProject = """
        @echo off
        set RD=
        set PROJECT=%~n2
        :loop
        if "%~1"=="" goto done
        if "%~1"=="--results-directory" set "RD=%~2"
        shift
        goto loop
        :done
        if "%RD%"=="" exit /b 0
        echo started> "%CD%\%PROJECT%.started"
        set /a LOOKS=0
        :wait
        if exist "%CD%\LibTests.started" if exist "%CD%\OtherTests.started" goto both
        set /a LOOKS+=1
        if %LOOKS% geq 600 goto alone
        ping -n 2 127.0.0.1 > nul
        goto wait
        :alone
        type "%CD%\result.trx" > "%RD%\r.trx"
        exit /b 3
        :both
        type "%CD%\result.trx" > "%RD%\r.trx"
        """;

    [Fact]
    public async Task Affected_scope_runs_the_picked_test_projects_at_the_same_time_and_sums_their_results()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var fake = new FakeDotnetOnPath(FakeDotnetWaitingForTheOtherProject);
        var files = TwoProjectFiles();
        files["src/Other/b.cs"] = "class B {}\n";
        using var repo = await TestRepo.CreateAsync(files);
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("src/Lib/a.cs", "class A { int x; }\n");
        repo.Write("src/Other/b.cs", "class B { int y; }\n");
        var head = await repo.Git.CommitAllAsync(repo.Root, "change both libraries");
        var config = new AutopilotConfig
        {
            Gate = new GateConfig { Scope = "affected" },
            Commands = new CommandsConfig { Build = "echo ok", Test = "dotnet test \"Autopilot.slnx\"" },
        };
        var lines = new List<string>();
        var progress = new GateProgress(line => lines.Add(line), _ => { });

        GateInput input;
        using (GateProgress.Begin(progress))
        {
            input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head!, NoEvidence, CancellationToken.None);
        }

        Assert.True(input.Tests.TestsSucceeded, input.Tests.Log);
        Assert.True(input.Tests.TestCountsKnown, input.Tests.Log);
        // Both projects ran on each side, 3 tests each.
        Assert.Equal(6, input.Tests.TestCountBefore);
        Assert.Equal(6, input.Tests.TestCountAfter);
        Assert.Contains("== gate-head: the 2 test projects run at the same time", input.Tests.Log, StringComparison.Ordinal);
        // The output of each project follows in plan order.
        var log = input.Tests.Log;
        Assert.True(log.IndexOf("LibTests.csproj\" --filter", StringComparison.Ordinal) < log.IndexOf("OtherTests.csproj\" --filter", StringComparison.Ordinal), log);
        Assert.Equal(2, lines.Count(l => l.Contains("gate-head test started", StringComparison.Ordinal)));
        Assert.Equal(2, lines.Count(l => l.Contains("gate-head test ended with exit code 0", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Affected_scope_with_a_shared_file_change_runs_the_full_suite_and_says_why()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(TwoProjectFiles());
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("Directory.Build.props", "<Project />");
        var head = await repo.Git.CommitAllAsync(repo.Root, "props");
        var config = new AutopilotConfig
        {
            Gate = new GateConfig { Scope = "affected" },
            Commands = new CommandsConfig { Build = "echo ok", Test = "dotnet test" },
        };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head!, NoEvidence, CancellationToken.None);

        Assert.True(input.Tests.TestCountsKnown, input.Tests.Log);
        Assert.Contains("gate scope: full by fallback (Directory.Build.props is a shared file", input.Tests.Log);
        Assert.DoesNotContain("--no-build", input.Tests.Log);
    }

    [Fact]
    public async Task Affected_scope_with_a_custom_test_report_runs_the_full_suite_and_says_why()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(TwoProjectFiles());
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("src/Lib/a.cs", "class A { int x; }\n");
        var head = await repo.Git.CommitAllAsync(repo.Root, "change lib");
        var config = new AutopilotConfig
        {
            Gate = new GateConfig { Scope = "affected", TestReport = new TestReportConfig { Kind = TestReportKinds.Junit, Path = "reports/*.xml" } },
            Commands = new CommandsConfig { Build = "echo ok", Test = "dotnet test" },
        };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head!, NoEvidence, CancellationToken.None);

        Assert.Contains("gate scope: full by fallback (gate.testReport is set", input.Tests.Log);
        Assert.DoesNotContain("--no-build", input.Tests.Log);
    }

    [Fact]
    public async Task Full_scope_log_says_full()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        var commit = await repo.Git.GetCommitAsync("main");
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo ok", Test = "dotnet test" } };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", commit, commit, NoEvidence, CancellationToken.None);

        Assert.Contains("gate scope: full (all tests of the solution)", input.Tests.Log);
    }

    [Fact]
    public async Task Build_and_test_commands_get_a_clean_environment()
    {
        var secret = "AUTOPILOT_TEST_SECRET_" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var other = "SOME_TOKEN_" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        Environment.SetEnvironmentVariable(secret, "leaked-autopilot");
        Environment.SetEnvironmentVariable(other, "leaked-other");
        Environment.SetEnvironmentVariable("MY_PASSED_VAR_X", "passed");
        try
        {
            using var repo = await TestRepo.CreateAsync();
            var commit = await repo.Git.GetCommitAsync("main");
            var print = OperatingSystem.IsWindows() ? "set" : "env";
            var config = new AutopilotConfig
            {
                Commands = new CommandsConfig { Build = print, Test = print },
                PassEnvironment = ["MY_PASSED_VAR_X"],
            };

            var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", commit, commit, NoEvidence, CancellationToken.None);

            Assert.DoesNotContain("leaked-", input.Tests.Log);
            Assert.Contains("MY_PASSED_VAR_X=passed", input.Tests.Log);
            Assert.Contains("MSBUILDDISABLENODEREUSE=1", input.Tests.Log);
            Assert.Contains("DOTNET_CLI_UI_LANGUAGE=en", input.Tests.Log);
        }
        finally
        {
            Environment.SetEnvironmentVariable(secret, null);
            Environment.SetEnvironmentVariable(other, null);
            Environment.SetEnvironmentVariable("MY_PASSED_VAR_X", null);
        }
    }

    private const string NewTestFile = "tests/Demo.Tests/NewFeatureTests.cs";
    private const string OtherTestFile = "tests/Demo.Tests/OtherTests.cs";

    private static string TrxWithResults(params (string Name, string Outcome)[] results)
    {
        var failed = results.Count(r => r.Outcome == "Failed");
        var items = string.Concat(results.Select(r => $"<UnitTestResult testName=\"{r.Name}\" outcome=\"{r.Outcome}\" />"));
        return Trx(results.Length, 0, failed).Replace("</TestRun>", $"<Results>{items}</Results></TestRun>", StringComparison.Ordinal);
    }

    /// <summary>A repo whose branch adds two test classes (and a marker file, which the base lacks), plus the head commit.</summary>
    private static async Task<(string Base, string Head)> CommitNewTestsAsync(TestRepo repo, bool withTests = true)
    {
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("new.marker", "x");
        if (withTests)
        {
            repo.Write(NewTestFile, "namespace Demo.Tests; public class NewFeatureTests { [Fact] public void Works() { } }\n");
            repo.Write(OtherTestFile, "namespace Demo.Tests; public class OtherTests { [Fact] public void Fine() { } }\n");
        }

        return (baseCommit, (await repo.Git.CommitAllAsync(repo.Root, "add tests"))!);
    }

    private static string BuildFailingOnBaseWith(string how) =>
        $"if exist tests\\Demo.Tests\\NewFeatureTests.cs if not exist new.marker {how}";

    [Fact]
    public async Task New_tests_are_run_on_a_base_worktree_and_classified_fails_or_passes()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(TrxWithResults(
            ("Demo.Tests.NewFeatureTests.Works", "Failed"), ("Demo.Tests.OtherTests.Fine", "Passed"))));
        var (baseCommit, head) = await CommitNewTestsAsync(repo);
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test" } };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        var result = input.Tests.NewTestsOnBase;
        Assert.NotNull(result);
        Assert.Equal(BaseTestOutcome.FailsOnBase, Assert.Single(result, r => r.ClassName == "NewFeatureTests").Outcome);
        Assert.Equal(BaseTestOutcome.PassesOnBase, Assert.Single(result, r => r.ClassName == "OtherTests").Outcome);
        Assert.Equal(NewTestFile, Assert.Single(result, r => r.ClassName == "NewFeatureTests").File);
        Assert.Contains("gate-basetests", input.Tests.Log);
        Assert.Contains("--filter \"FullyQualifiedName~Demo.Tests.NewFeatureTests.|FullyQualifiedName~Demo.Tests.OtherTests.\"", input.Tests.Log);
        Assert.Empty(Directory.GetDirectories(repo.WorktreeRoot));
    }

    [Fact]
    public async Task New_tests_that_do_not_build_on_the_base_are_DoesNotBuildOnBase()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        var (baseCommit, head) = await CommitNewTestsAsync(repo);
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = BuildFailingOnBaseWith("exit /b 1"), Test = "dotnet test" } };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        Assert.True(input.Tests.BuildSucceeded, input.Tests.Log);
        Assert.NotNull(input.Tests.NewTestsOnBase);
        Assert.All(input.Tests.NewTestsOnBase, r => Assert.Equal(BaseTestOutcome.DoesNotBuildOnBase, r.Outcome));
        Assert.Equal(2, input.Tests.NewTestsOnBase.Count);
        Assert.Empty(Directory.GetDirectories(repo.WorktreeRoot));
    }

    [Fact]
    public async Task A_timeout_of_the_new_tests_step_is_recorded_and_does_not_stop_the_gate()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        var (baseCommit, head) = await CommitNewTestsAsync(repo);
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = BuildFailingOnBaseWith("ping -n 30 127.0.0.1 > nul"), Test = "dotnet test" } };
        var collector = new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { CommandTimeoutOverride = TimeSpan.FromSeconds(3) };

        var input = await collector.CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        // A timeout says nothing about the tests: the run was not possible, so the gate keeps the added-line check and warns.
        Assert.True(input.Tests.BuildSucceeded, input.Tests.Log);
        Assert.Null(input.Tests.NewTestsOnBase);
        Assert.Contains("timed out on the base", input.Tests.Log);
        Assert.Empty(Directory.GetDirectories(repo.WorktreeRoot));
    }

    [Fact]
    public async Task Changed_test_files_without_a_test_class_give_an_empty_list_for_dotnet()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("tests/Demo.Tests/Helpers.cs", "namespace Demo.Tests; public static class Helpers { // a comment\n }\n");
        var head = (await repo.Git.CommitAllAsync(repo.Root, "helper only"))!;
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test" } };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        Assert.NotNull(input.Tests.NewTestsOnBase);
        Assert.Empty(input.Tests.NewTestsOnBase);
        Assert.DoesNotContain("gate-basetests", input.Tests.Log);
    }

    [Fact]
    public async Task A_web_test_file_alone_gives_null_and_next_to_a_dotnet_helper_without_a_class_gives_an_empty_list()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("web/src/App.test.tsx", "import { test } from 'vitest';\ntest('renders', () => {});\n");
        var webHead = (await repo.Git.CommitAllAsync(repo.Root, "web test"))!;
        var config = new AutopilotConfig
        {
            Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test" },
            Gate = new GateConfig { TestPaths = ["tests/**", "web/src/**/*.test.tsx"] },
        };

        var webOnly = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, webHead, NoEvidence, CancellationToken.None);

        Assert.Null(webOnly.Tests.NewTestsOnBase);

        repo.Write("tests/Demo.Tests/Helpers.cs", "namespace Demo.Tests; public static class Helpers { // a comment\n }\n");
        var mixedHead = (await repo.Git.CommitAllAsync(repo.Root, "helper"))!;

        var mixed = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, mixedHead, NoEvidence, CancellationToken.None);

        Assert.NotNull(mixed.Tests.NewTestsOnBase);
        Assert.Empty(mixed.Tests.NewTestsOnBase);
    }

    [Fact]
    public async Task A_python_test_file_alone_gives_null_for_dotnet()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("tests/tools/test_report.py", "def test_report():\n    assert True\n");
        var head = (await repo.Git.CommitAllAsync(repo.Root, "python test"))!;
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test" } };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        Assert.Null(input.Tests.NewTestsOnBase);
    }

    [Theory]
    [InlineData("tests/Demo.Tests/data.json")]
    [InlineData("tests/Demo.Tests/data.json", "tests/tools/test_report.py")]
    [InlineData("tests/Demo.Tests/Helpers.fs")]
    [InlineData("tests/Demo.Tests/data.json", "web/src/App.test.tsx")]
    public async Task A_source_change_with_a_test_file_that_is_not_web_code_and_has_no_class_gives_an_empty_list(params string[] testFiles)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("src/Demo/Code.cs", "namespace Demo; public static class Code { }\n");
        foreach (var testFile in testFiles)
        {
            repo.Write(testFile, "// a line\n");
        }

        var head = (await repo.Git.CommitAllAsync(repo.Root, "source and test files"))!;
        var config = new AutopilotConfig
        {
            Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test" },
            Gate = new GateConfig { TestPaths = ["tests/**", "web/src/**/*.test.tsx"] },
        };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        Assert.NotNull(input.Tests.NewTestsOnBase);
        Assert.Empty(input.Tests.NewTestsOnBase);
    }

    [Fact]
    public async Task An_error_making_the_base_worktree_skips_the_step_without_throwing()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        var (baseCommit, head) = await CommitNewTestsAsync(repo);
        // A file where the worktree should go: git cannot add the worktree there.
        Directory.CreateDirectory(repo.WorktreeRoot);
        File.WriteAllText(Path.Combine(repo.WorktreeRoot, GateFactsCollector.InternalName("001", "gate-basetests")), "in the way");
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test" } };
        // A fresh base run keeps its worktree for the new tests (ADR 0329) and never reaches the blocked path. A cached base does: the first
        // run fills the cache, the second one takes the base from it and makes a new gate-basetests worktree.
        var cache = Path.Combine(Path.GetTempPath(), "base-cache-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { BaseCacheFolder = cache }.CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

            var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { BaseCacheFolder = cache }.CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

            Assert.True(input.Tests.BuildSucceeded, input.Tests.Log);
            Assert.Null(input.Tests.NewTestsOnBase);
            Assert.Contains("gate-basetests: skipped", input.Tests.Log);
        }
        finally
        {
            if (Directory.Exists(cache))
            {
                Directory.Delete(cache, true);
            }
        }
    }

    [Fact]
    public async Task New_tests_on_base_is_null_and_nothing_runs_when_the_branch_has_no_test_files()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var fake = new FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(Files(Trx(3, 0)));
        var (baseCommit, head) = await CommitNewTestsAsync(repo, withTests: false);
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test" } };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot).CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        Assert.Null(input.Tests.NewTestsOnBase);
        Assert.DoesNotContain("gate-basetests", input.Tests.Log);
    }

    /// <summary>Records every command and answers it without a real dotnet: a test run writes a TRX that passes the classes in its filter.</summary>
    private sealed class RecordingLauncher(Func<string, string, bool>? failsBuild = null, Func<string, string, bool, string?>? trx = null) : IProcessLauncher
    {
        private readonly HashSet<string> _solutionBuilt = new(StringComparer.Ordinal);
        private int _builds;

        public List<(string Dir, string Command)> Runs { get; } = [];

        public int MostBuildsAtOnce { get; private set; }

        /// <summary>
        /// The build commands of a step. A build in the folder of gate-base that is followed there by the run of a new test class is the
        /// build of gate-basetests in the worktree the base run kept (ADR 0329), not a build of the base.
        /// </summary>
        public IEnumerable<string> Builds(string label)
        {
            List<(string Dir, string Command)> runs;
            lock (Runs)
            {
                runs = [.. Runs];
            }

            return runs.Select((r, i) => (Run: r, Index: i))
                .Where(x => x.Run.Command.StartsWith("dotnet build", StringComparison.Ordinal) && StepOf(runs, x.Index) == label)
                .Select(x => x.Run.Command);
        }

        private static string StepOf(List<(string Dir, string Command)> runs, int index)
        {
            var dir = runs[index].Dir;
            var step = System.Text.RegularExpressions.Regex.Match(dir, "@(gate-[a-z]+)-").Groups[1].Value;
            if (step == "gate-base"
                && runs.Skip(index + 1).FirstOrDefault(r => r.Dir == dir && r.Command.StartsWith("dotnet test", StringComparison.Ordinal)) is { Command: { } test }
                && System.Text.RegularExpressions.Regex.IsMatch(test, "FullyQualifiedName~[\\w.]+\\.[|\"]"))
            {
                return "gate-basetests";
            }

            return step;
        }

        public async Task<ProcessResult> RunShellAsync(ShellLaunch launch, CancellationToken ct)
        {
            var isBuild = launch.CommandLine.StartsWith("dotnet build", StringComparison.Ordinal);
            lock (Runs)
            {
                Runs.Add((launch.WorkingDirectory, launch.CommandLine));
                if (launch.CommandLine.StartsWith("dotnet build", StringComparison.Ordinal) && !launch.CommandLine.Contains("proj\"", StringComparison.Ordinal))
                {
                    _solutionBuilt.Add(launch.WorkingDirectory);
                }
                else if (isBuild)
                {
                    _solutionBuilt.Remove(launch.WorkingDirectory);
                }

                if (isBuild)
                {
                    MostBuildsAtOnce = Math.Max(MostBuildsAtOnce, ++_builds);
                }
            }

            try
            {
                await Task.Delay(20, ct); // pause-allowed: lets overlapping builds show up in MostBuildsAtOnce; no wall-clock assertion
                var folder = System.Text.RegularExpressions.Regex.Match(launch.CommandLine, "--results-directory \"([^\"]+)\"");
                if (folder.Success)
                {
                    var classes = System.Text.RegularExpressions.Regex.Matches(launch.CommandLine, @"FullyQualifiedName~([\w.]+?)\.(?=[|""])").Select(m => m.Groups[1].Value).ToList();
                    Directory.CreateDirectory(folder.Groups[1].Value);
                    var report = trx?.Invoke(launch.WorkingDirectory, launch.CommandLine, _solutionBuilt.Contains(launch.WorkingDirectory))
                        ?? (classes.Count == 0 ? Trx(3, 0) : TrxWithResults([.. classes.Select(c => (c + ".Works", "Passed"))]));
                    if (report.Length > 0)
                    {
                        File.WriteAllText(Path.Combine(folder.Groups[1].Value, "r.trx"), report);
                    }
                }

                var fails = isBuild && failsBuild?.Invoke(launch.WorkingDirectory, launch.CommandLine) == true;
                var failedTests = folder.Success && File.Exists(Path.Combine(folder.Groups[1].Value, "r.trx"))
                    && File.ReadAllText(Path.Combine(folder.Groups[1].Value, "r.trx")).Contains("outcome=\"Failed\"", StringComparison.Ordinal);
                return new ProcessResult(fails || failedTests ? 1 : 0, string.Empty, string.Empty, fails ? "error CS0103: does not compile" : "ok", false, TimeSpan.Zero);
            }
            finally
            {
                if (isBuild)
                {
                    lock (Runs)
                    {
                        _builds--;
                    }
                }
            }
        }
    }

    private static AutopilotConfig SolutionConfig(string scope = "affected", string build = "dotnet build \"Autopilot.slnx\"", bool onlyTestProjects = true) => new()
    {
        Gate = new GateConfig { Scope = scope, BaseBuildsOnlyTestProjects = onlyTestProjects },
        Commands = new CommandsConfig { Build = build, Test = "dotnet test \"Autopilot.slnx\"" },
    };

    private static string NewTest(string name) => $"namespace Demo.Tests; public class {name} {{ [Fact] public void Works() {{ }} }}\n";

    [Fact]
    public async Task The_base_builds_only_the_test_projects_its_plan_runs_and_the_head_builds_the_solution()
    {
        using var repo = await TestRepo.CreateAsync(TwoProjectFiles());
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("src/Lib/a.cs", "class A { int x; }\n");
        repo.Write("tests/LibTests/NewLibTests.cs", NewTest("NewLibTests"));
        var head = (await repo.Git.CommitAllAsync(repo.Root, "change lib"))!;
        var launcher = new RecordingLauncher();

        var input = await new GateFactsCollector(repo.Git, SolutionConfig(), repo.WorktreeRoot) { Launcher = launcher }
            .CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        Assert.True(input.Tests.TestsSucceeded, input.Tests.Log);
        Assert.Equal(["dotnet build \"Autopilot.slnx\""], launcher.Builds("gate-head"));
        Assert.Equal(["dotnet build \"tests/LibTests/LibTests.csproj\""], launcher.Builds("gate-base"));
        Assert.Equal(["dotnet build \"Autopilot.slnx\""], launcher.Builds("gate-basetests"));
        Assert.Equal(BaseTestOutcome.PassesOnBase, Assert.Single(input.Tests.NewTestsOnBase!).Outcome);
    }

    [Fact]
    public async Task A_full_plan_and_a_build_that_is_not_a_plain_solution_build_keep_the_configured_build_on_the_base()
    {
        using var repo = await TestRepo.CreateAsync(TwoProjectFiles());
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("src/Lib/a.cs", "class A { int x; }\n");
        repo.Write("tests/LibTests/NewLibTests.cs", NewTest("NewLibTests"));
        var head = (await repo.Git.CommitAllAsync(repo.Root, "change lib"))!;

        foreach (var (scope, build) in new[] { ("full", "dotnet build \"Autopilot.slnx\""), ("affected", "dotnet build \"Autopilot.slnx\" && dotnet build other.slnx") })
        {
            var launcher = new RecordingLauncher();
            var input = await new GateFactsCollector(repo.Git, SolutionConfig(scope, build), repo.WorktreeRoot) { Launcher = launcher }
                .CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

            Assert.True(input.Tests.BuildSucceeded, input.Tests.Log);
            foreach (var label in new[] { "gate-head", "gate-base", "gate-basetests" })
            {
                Assert.True(launcher.Builds(label).Contains(build), $"{scope}: {label} did not run the configured build");
                Assert.DoesNotContain(launcher.Runs, r => r.Command.Contains("LibTests.csproj\"", StringComparison.Ordinal) && r.Command.StartsWith("dotnet build", StringComparison.Ordinal));
            }
        }

        Assert.True(GateFactsCollector.IsPlainSolutionBuild("dotnet build \"Autopilot.slnx\" -c Release"));
        Assert.True(GateFactsCollector.IsPlainSolutionBuild("dotnet build"));
        Assert.False(GateFactsCollector.IsPlainSolutionBuild("dotnet build a.slnx && echo x"));
        Assert.False(GateFactsCollector.IsPlainSolutionBuild("dotnet build a.slnx; echo x"));
        Assert.False(GateFactsCollector.IsPlainSolutionBuild("dotnet build src/App/App.csproj"));
        Assert.False(GateFactsCollector.IsPlainSolutionBuild("npm run build"));
    }

    [Fact]
    public async Task A_base_result_built_for_one_project_does_not_serve_a_plan_with_two_and_builds_never_overlap()
    {
        using var repo = await TestRepo.CreateAsync(TwoProjectFiles());
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("src/Lib/a.cs", "class A { int x; }\n");
        var one = (await repo.Git.CommitAllAsync(repo.Root, "change lib"))!;
        repo.Write("src/Other/b.cs", "class B { int y; }\n");
        var two = (await repo.Git.CommitAllAsync(repo.Root, "change other"))!;
        var cache = Path.Combine(repo.WorktreeRoot, "..", "base-cache-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var launcher = new RecordingLauncher();
            GateFactsCollector Collector() => new(repo.Git, SolutionConfig(), repo.WorktreeRoot) { Launcher = launcher, BaseCacheFolder = cache };

            await Collector().CollectAsync("001", baseCommit, one, NoEvidence, CancellationToken.None);
            var again = await Collector().CollectAsync("001", baseCommit, one, NoEvidence, CancellationToken.None);
            Assert.Contains(again.Tests.Log.Split('\n'), l => l.StartsWith("== gate-base", StringComparison.Ordinal) && l.Contains("reused the cached result", StringComparison.Ordinal));

            launcher.Runs.Clear();
            var both = await Collector().CollectAsync("001", baseCommit, two, NoEvidence, CancellationToken.None);

            Assert.DoesNotContain(both.Tests.Log.Split('\n'), l => l.StartsWith("== gate-base", StringComparison.Ordinal) && l.Contains("reused the cached result", StringComparison.Ordinal));
            Assert.Equal(["dotnet build \"tests/LibTests/LibTests.csproj\"", "dotnet build \"tests/OtherTests/OtherTests.csproj\""], launcher.Builds("gate-base"));
            Assert.Equal(1, launcher.MostBuildsAtOnce);
        }
        finally
        {
            if (Directory.Exists(cache))
            {
                Directory.Delete(cache, true);
            }
        }
    }

    [Theory]
    [InlineData("dotnet build", true)]
    [InlineData("dotnet build a.slnx -c Release", true)]
    [InlineData("dotnet build \"my app.sln\" --configuration=Release -p:Name=Value --no-restore -v q", true)]
    [InlineData("dotnet build a.slnf /p:Name=Value -warnaserror", true)]
    [InlineData("dotnet build .", false)]
    [InlineData("dotnet build src", false)]
    [InlineData("dotnet build dirs.proj", false)]
    [InlineData("dotnet build a.fsproj", false)]
    [InlineData("dotnet build a.vbproj", false)]
    [InlineData("dotnet build 'a.slnx'", false)]
    [InlineData("dotnet build a.slnx b.slnx", false)]
    [InlineData("dotnet build a.slnx Release", false)]
    [InlineData("dotnet build a.slnx --no-dependencies", false)]
    [InlineData("dotnet build a.slnx -t:Pack", false)]
    [InlineData("dotnet build a.slnx -o out", false)]
    [InlineData("dotnet build a.slnx -c", false)]
    [InlineData("dotnet build $SOLUTION", false)]
    public void Only_a_build_with_at_most_one_solution_target_and_known_options_is_limited_to_projects(string command, bool plain) =>
        Assert.Equal(plain, GateFactsCollector.IsPlainSolutionBuild(command));

    /// <summary>A repository with a change in Lib and a new test class for it; the branch tip and the base.</summary>
    private static async Task<(string Base, string Head)> LibChangeAsync(TestRepo repo)
    {
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("src/Lib/a.cs", "class A { int x; }\n");
        repo.Write("tests/LibTests/NewLibTests.cs", NewTest("NewLibTests"));
        return (baseCommit, (await repo.Git.CommitAllAsync(repo.Root, "change lib"))!);
    }

    private const string ProjectBuild = "dotnet build \"tests/LibTests/LibTests.csproj\"";
    private const string SolutionBuild = "dotnet build \"Autopilot.slnx\"";

    [Fact]
    public async Task A_build_with_a_folder_as_target_is_run_as_configured_on_the_base()
    {
        using var repo = await TestRepo.CreateAsync(TwoProjectFiles());
        var (baseCommit, head) = await LibChangeAsync(repo);
        var launcher = new RecordingLauncher();

        await new GateFactsCollector(repo.Git, SolutionConfig(build: "dotnet build ."), repo.WorktreeRoot) { Launcher = launcher }
            .CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        Assert.Equal(["dotnet build ."], launcher.Builds("gate-base"));
        Assert.Equal(["dotnet build ."], launcher.Builds("gate-basetests"));
    }

    [Fact]
    public async Task A_project_that_does_not_build_alone_is_built_with_the_configured_build_instead()
    {
        using var repo = await TestRepo.CreateAsync(TwoProjectFiles());
        var (baseCommit, head) = await LibChangeAsync(repo);
        var launcher = new RecordingLauncher((dir, command) => dir.Contains("@gate-base-", StringComparison.Ordinal) && command == ProjectBuild);

        var input = await new GateFactsCollector(repo.Git, SolutionConfig(), repo.WorktreeRoot) { Launcher = launcher }
            .CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        Assert.Equal([ProjectBuild, SolutionBuild], launcher.Builds("gate-base"));
        Assert.True(input.Tests.TestCountsKnown, input.Tests.Log);
        Assert.Equal(3, input.Tests.TestCountBefore);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("no report")]
    [InlineData("no test")]
    public async Task A_project_only_base_run_that_is_not_wholly_good_is_made_again_and_only_the_second_result_is_cached(string what)
    {
        using var repo = await TestRepo.CreateAsync(TwoProjectFiles());
        var (baseCommit, head) = await LibChangeAsync(repo);
        // Only without the configured build, as for a test that reads the output of a project it does not reference.
        var launcher = new RecordingLauncher(trx: (dir, _, solutionBuilt) => solutionBuilt || !dir.Contains("@gate-base-", StringComparison.Ordinal) ? null
            : what == "failed" ? TrxWithResults(("Demo.Tests.Reads.Output", "Failed")) : what == "no test" ? Trx(0, 0) : string.Empty);
        var cache = Path.Combine(repo.WorktreeRoot, "..", "base-cache-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            GateFactsCollector Collector() => new(repo.Git, SolutionConfig(), repo.WorktreeRoot) { Launcher = launcher, BaseCacheFolder = cache };

            var input = await Collector().CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

            Assert.Equal([ProjectBuild, SolutionBuild], launcher.Builds("gate-base"));
            Assert.Null(input.Tests.BaseRed);
            Assert.Equal(3, input.Tests.TestCountBefore);
            var again = await Collector().CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);
            Assert.Null(again.Tests.BaseRed);
            Assert.Equal(3, again.Tests.TestCountBefore);
        }
        finally
        {
            if (Directory.Exists(cache))
            {
                Directory.Delete(cache, true);
            }
        }
    }

    [Fact]
    public async Task A_test_project_the_configured_build_does_not_cover_is_not_built_alone_on_the_base()
    {
        var files = TwoProjectFiles();
        files["Autopilot.slnx"] = "<Solution><Project Path=\"src/Lib/Lib.csproj\" /></Solution>";
        using var repo = await TestRepo.CreateAsync(files);
        var (baseCommit, head) = await LibChangeAsync(repo);
        var launcher = new RecordingLauncher();

        await new GateFactsCollector(repo.Git, SolutionConfig(), repo.WorktreeRoot) { Launcher = launcher }
            .CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        Assert.Equal([SolutionBuild], launcher.Builds("gate-base"));
    }

    [Fact]
    public async Task Without_the_setting_the_base_is_built_as_configured()
    {
        Assert.False(new GateConfig().BaseBuildsOnlyTestProjects);
        using var repo = await TestRepo.CreateAsync(TwoProjectFiles());
        var (baseCommit, head) = await LibChangeAsync(repo);
        var launcher = new RecordingLauncher();

        await new GateFactsCollector(repo.Git, SolutionConfig(onlyTestProjects: false), repo.WorktreeRoot) { Launcher = launcher }
            .CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        Assert.Equal([SolutionBuild], launcher.Builds("gate-base"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_cached_base_result_does_not_serve_a_gate_with_the_other_value_of_the_setting(bool first)
    {
        using var repo = await TestRepo.CreateAsync(TwoProjectFiles());
        var (baseCommit, head) = await LibChangeAsync(repo);
        var cache = Path.Combine(repo.WorktreeRoot, "..", "base-cache-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var launcher = new RecordingLauncher();
            async Task RunAsync(bool onlyTestProjects)
            {
                launcher.Runs.Clear();
                await new GateFactsCollector(repo.Git, SolutionConfig(onlyTestProjects: onlyTestProjects), repo.WorktreeRoot) { Launcher = launcher, BaseCacheFolder = cache }
                    .CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);
            }

            await RunAsync(first);
            await RunAsync(!first);
            Assert.Equal([first ? SolutionBuild : ProjectBuild], launcher.Builds("gate-base"));
            await RunAsync(first);
            Assert.Empty(launcher.Builds("gate-base"));
        }
        finally
        {
            if (Directory.Exists(cache))
            {
                Directory.Delete(cache, true);
            }
        }
    }

    // The gate reads the settings it was made with (the project's own config), never a config file of a checkout it builds. A branch
    // that edits that file also gets a full plan, because the file belongs to no project, so no project is built by itself for it.
    [Fact]
    public async Task A_config_file_in_the_checkout_does_not_switch_the_setting_on()
    {
        var files = TwoProjectFiles();
        files[".autopilot/autopilot.json"] = "{ \"gate\": { \"scope\": \"affected\", \"baseBuildsOnlyTestProjects\": true } }";
        using var repo = await TestRepo.CreateAsync(files);
        var (baseCommit, head) = await LibChangeAsync(repo);
        var launcher = new RecordingLauncher();

        var input = await new GateFactsCollector(repo.Git, SolutionConfig(onlyTestProjects: false), repo.WorktreeRoot) { Launcher = launcher }
            .CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        Assert.Contains("gate scope: affected", input.Tests.Log, StringComparison.Ordinal);
        Assert.Equal([SolutionBuild], launcher.Builds("gate-base"));
    }

    /// <summary>
    /// A gate with a fresh base run whose test run changes files (ADR 0329). The base build writes <c>bin/app.dll</c>; the base test run
    /// leaves an untracked file, edits a tracked file and makes <paramref name="change"/> in the ignored files. What the build of the new
    /// tests finds in its folder is returned. The repository ignores bin, obj and *.gen.cs. <paramref name="answer"/> is passes, fails,
    /// nobuild (the build of the new tests fails in every folder), or nobuild-reused (it fails only in the reused base worktree).
    /// </summary>
    private static async Task<(GateInput Input, RecordingLauncher Launcher, string Seen)> KeptBaseRunAsync(string answer, string? change, string? cache = null)
    {
        var files = TwoProjectFiles();
        files[".gitignore"] = "bin/\nobj/\n*.gen.cs\n";
        using var repo = await TestRepo.CreateAsync(files);
        var (baseCommit, head) = await LibChangeAsync(repo);
        var seen = "";
        var newTestsBuilds = 0;

        var launcher = new RecordingLauncher(
            failsBuild: (dir, _) =>
            {
                var inBase = dir.Contains("@gate-base-", StringComparison.Ordinal);
                var ofNewTests = dir.Contains("@gate-basetests-", StringComparison.Ordinal) || (inBase && File.Exists(Path.Combine(dir, "bin", "app.dll")));
                if (ofNewTests)
                {
                    newTestsBuilds++;
                    seen = $"leftover={File.Exists(Path.Combine(dir, "leftover.txt"))};dirty={File.ReadAllText(Path.Combine(dir, "src", "Lib", "a.cs")).Contains("dirty", StringComparison.Ordinal)};"
                        + $"out.db={File.Exists(Path.Combine(dir, "bin", "out.db"))};gen={File.Exists(Path.Combine(dir, "src", "Lib", "x.gen.cs"))};app={(File.Exists(Path.Combine(dir, "bin", "app.dll")) ? File.ReadAllText(Path.Combine(dir, "bin", "app.dll")) : "none")}";
                }

                if (dir.Contains("@gate-base", StringComparison.Ordinal) && !File.Exists(Path.Combine(dir, "bin", "app.dll")))
                {
                    Directory.CreateDirectory(Path.Combine(dir, "bin"));
                    File.WriteAllText(Path.Combine(dir, "bin", "app.dll"), "built");
                }

                return ofNewTests && (answer == "nobuild" || (answer == "nobuild-reused" && inBase));
            },
            trx: (dir, command, _) =>
            {
                if (dir.Contains("@gate-base-", StringComparison.Ordinal) && !command.Contains("FullyQualifiedName~", StringComparison.Ordinal))
                {
                    File.WriteAllText(Path.Combine(dir, "leftover.txt"), "left");
                    File.WriteAllText(Path.Combine(dir, "src", "Lib", "a.cs"), "class A { /* dirty */ }\n");
                    switch (change)
                    {
                        case "add": File.WriteAllText(Path.Combine(dir, "bin", "out.db"), "db"); break;
                        case "change": File.WriteAllText(Path.Combine(dir, "bin", "app.dll"), "changed"); break;
                        case "remove": File.Delete(Path.Combine(dir, "bin", "app.dll")); break;
                        case "source": File.WriteAllText(Path.Combine(dir, "src", "Lib", "x.gen.cs"), "class Gen {}\n"); break;
                    }

                    return null;
                }

                return answer == "fails" && command.Contains("FullyQualifiedName~", StringComparison.Ordinal)
                    ? TrxWithResults(("Demo.Tests.NewLibTests.Works", "Failed"))
                    : null;
            });

        var input = await new GateFactsCollector(repo.Git, SolutionConfig("full", onlyTestProjects: false), repo.WorktreeRoot) { Launcher = launcher, BaseCacheFolder = cache }
            .CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        Assert.Empty(Directory.GetDirectories(repo.WorktreeRoot));
        var retried = change is null && answer is "nobuild" or "nobuild-reused";
        Assert.Equal(retried ? 2 : 1, newTestsBuilds);
        return (input, launcher, seen);
    }

    // The answers "fails on base", "passes on base" and "does not build on base" are the same whether the worktree of the base run is reused
    // or a new one is made; a file the base test run left (untracked, tracked or ignored) never reaches the build of the new tests; and an
    // ignored file that the base test run added, changed or removed (bin, obj, an ignored source file) leads to a new worktree, said in the log.
    [Theory]
    [InlineData("passes", null, null)]
    [InlineData("fails", null, null)]
    [InlineData("passes", "add", "added bin/out.db")]
    [InlineData("fails", "add", "added bin/out.db")]
    [InlineData("nobuild", "add", "added bin/out.db")]
    [InlineData("passes", "change", "changed bin/app.dll")]
    [InlineData("passes", "remove", "removed bin/app.dll")]
    [InlineData("passes", "source", "added src/Lib/x.gen.cs")]
    public async Task The_base_worktree_is_reused_only_when_its_ignored_files_are_as_the_build_left_them_and_the_answer_is_the_same(string answer, string? change, string? reason)
    {
        var (input, launcher, seen) = await KeptBaseRunAsync(answer, change);

        var expected = answer switch { "fails" => BaseTestOutcome.FailsOnBase, "nobuild" => BaseTestOutcome.DoesNotBuildOnBase, _ => BaseTestOutcome.PassesOnBase };
        Assert.Equal(expected, Assert.Single(input.Tests.NewTestsOnBase!).Outcome);
        Assert.Contains("leftover=False;dirty=False;out.db=False;gen=False;", seen, StringComparison.Ordinal);
        if (reason is null)
        {
            Assert.Contains("reusing the worktree of gate-base", input.Tests.Log, StringComparison.Ordinal);
            Assert.DoesNotContain(launcher.Runs, r => r.Dir.Contains("@gate-basetests-", StringComparison.Ordinal));
            // One worktree for the base and the new tests: both builds ran in it, and the new tests built on the output of the base build.
            Assert.Equal(2, launcher.Runs.Count(r => r.Dir.Contains("@gate-base-", StringComparison.Ordinal) && r.Command == SolutionBuild));
            Assert.EndsWith("app=built", seen, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("a new worktree is made, because the base test run changed the ignored files", input.Tests.Log, StringComparison.Ordinal);
            Assert.Contains(reason, input.Tests.Log, StringComparison.Ordinal);
            Assert.Contains(launcher.Runs, r => r.Dir.Contains("@gate-basetests-", StringComparison.Ordinal) && r.Command == SolutionBuild);
            Assert.EndsWith("app=none", seen, StringComparison.Ordinal);
        }
    }

    // A build that cannot run twice in one folder is no proof that the new tests do not build on the base: the step is repeated in a
    // new worktree and only that result counts.
    [Theory]
    [InlineData("nobuild-reused", BaseTestOutcome.PassesOnBase)]
    [InlineData("nobuild", BaseTestOutcome.DoesNotBuildOnBase)]
    public async Task A_build_that_fails_in_the_reused_worktree_is_repeated_in_a_new_one_and_only_that_result_counts(string answer, BaseTestOutcome expected)
    {
        var (input, launcher, seen) = await KeptBaseRunAsync(answer, null);

        Assert.Equal(expected, Assert.Single(input.Tests.NewTestsOnBase!).Outcome);
        Assert.Contains("reusing the worktree of gate-base", input.Tests.Log, StringComparison.Ordinal);
        Assert.Contains("the build failed in the reused worktree of gate-base", input.Tests.Log, StringComparison.Ordinal);
        Assert.Contains(launcher.Runs, r => r.Dir.Contains("@gate-basetests-", StringComparison.Ordinal) && r.Command == SolutionBuild);
        Assert.EndsWith("app=none", seen, StringComparison.Ordinal);
        Assert.Contains("leftover=False;dirty=False;", seen, StringComparison.Ordinal);
    }

    // A stop during the comparison takes the entry out of the list first; the folder must still go.
    [Fact]
    public async Task A_stop_during_the_comparison_removes_the_kept_worktree()
    {
        using var repo = await TestRepo.CreateAsync(TwoProjectFiles());
        var baseCommit = await repo.Git.GetCommitAsync("main");
        var kept = Path.Combine(repo.WorktreeRoot, "kept-base");
        await repo.Git.AddDetachedWorktreeAsync(kept, baseCommit, CancellationToken.None);
        var collector = new GateFactsCollector(repo.Git, SolutionConfig(), repo.WorktreeRoot);
        collector.keptBases["001"] = new GateFactsCollector.BaseKeep { Path = kept, Commit = baseCommit, Ignored = new Dictionary<string, string>() };
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => collector.TryReuseKeptBaseAsync("001", baseCommit, new System.Text.StringBuilder(), stopped.Token));

        Assert.False(Directory.Exists(kept));
        Assert.Empty(collector.keptBases);
    }

    [Fact]
    public async Task A_cached_base_makes_a_new_worktree_for_the_new_tests_and_gives_the_same_answer()
    {
        var cache = Path.Combine(Path.GetTempPath(), "base-cache-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            await KeptBaseRunAsync("passes", null, cache);
            var (input, launcher, _) = await KeptBaseRunAsync("passes", null, cache);

            Assert.Contains("reused the cached result", input.Tests.Log, StringComparison.Ordinal);
            Assert.DoesNotContain("reusing the worktree of gate-base", input.Tests.Log, StringComparison.Ordinal);
            Assert.Contains(launcher.Runs, r => r.Dir.Contains("@gate-basetests-", StringComparison.Ordinal) && r.Command == SolutionBuild);
            Assert.Equal(BaseTestOutcome.PassesOnBase, Assert.Single(input.Tests.NewTestsOnBase!).Outcome);
        }
        finally
        {
            if (Directory.Exists(cache))
            {
                Directory.Delete(cache, true);
            }
        }
    }

    /// <summary>The commands of the run of the new tests on the base, after a change in two projects with a new test class in each.</summary>
    private static async Task<(List<string> Commands, IReadOnlyList<BaseTestResult> Results)> NewTestsOnBaseCommandsAsync(
        string testCommand = "dotnet test \"Autopilot.slnx\"", Func<string, string, bool>? failsBuild = null)
    {
        using var repo = await TestRepo.CreateAsync(TwoProjectFiles());
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("src/Lib/a.cs", "class A { int x; }\n");
        repo.Write("src/Other/b.cs", "class B { int y; }\n");
        repo.Write("tests/LibTests/NewLibTests.cs", NewTest("NewLibTests"));
        repo.Write("tests/OtherTests/NewOtherTests.cs", NewTest("NewOtherTests"));
        var head = (await repo.Git.CommitAllAsync(repo.Root, "change both"))!;
        var launcher = new RecordingLauncher(failsBuild);
        var config = SolutionConfig();
        config = config with { Commands = config.Commands with { Test = testCommand } };

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { Launcher = launcher }
            .CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        return (launcher.Runs.Where(r => r.Dir.Contains("@gate-basetests-", StringComparison.Ordinal)).Select(r => r.Command).ToList(), input.Tests.NewTestsOnBase!);
    }

    // A file that a second project compiles as a link runs there too, so the classes are looked for in the whole solution.
    [Fact]
    public async Task New_tests_on_the_base_are_looked_for_in_the_whole_solution_not_in_the_nearest_project()
    {
        var (commands, _) = await NewTestsOnBaseCommandsAsync();

        Assert.Equal(2, commands.Count);
        Assert.Equal(SolutionBuild, commands[0]);
        Assert.StartsWith("dotnet test \"Autopilot.slnx\" --filter ", commands[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_filter_of_the_test_command_is_joined_with_the_classes_of_the_new_tests()
    {
        var (commands, _) = await NewTestsOnBaseCommandsAsync("dotnet test \"Autopilot.slnx\" --filter \"Category!=Slow\"");

        Assert.StartsWith("dotnet test \"Autopilot.slnx\" --filter \"(FullyQualifiedName~Demo.Tests.NewLibTests.|FullyQualifiedName~Demo.Tests.NewOtherTests.)&(Category!=Slow)\" --logger trx ", commands[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_test_that_does_not_compile_on_the_base_marks_every_new_class_as_the_configured_build_does()
    {
        var (commands, results) = await NewTestsOnBaseCommandsAsync(failsBuild: (dir, _) => dir.Contains("@gate-basetests-", StringComparison.Ordinal));

        Assert.Equal([SolutionBuild], commands);
        Assert.Equal(2, results.Count);
        Assert.All(results, r => Assert.Equal(BaseTestOutcome.DoesNotBuildOnBase, r.Outcome));
    }
}

public sealed class TrxTestCountsTests
{
    [Theory]
    [InlineData("dotnet test", true)]
    [InlineData("  dotnet test --no-build ", true)]
    [InlineData("Dotnet Test", true)]
    [InlineData("dotnet testx", false)]
    [InlineData("npm test", false)]
    [InlineData("make test", false)]
    [InlineData("dotnet test \"Platform.slnx\" && npm test --prefix web && .venv\\Scripts\\python -m pytest tools/report", false)]
    [InlineData("dotnet test || npm test", false)]
    public void Trx_logger_is_added_only_to_dotnet_test(string command, bool added)
    {
        var result = TrxTestCounts.WithTrxLogger(command, @"C:\r\@trx");

        if (added)
        {
            Assert.NotNull(result);
            Assert.EndsWith(" --logger trx --results-directory \"C:\\r\\@trx\"", result);
            Assert.StartsWith(command.Trim(), result);
        }
        else
        {
            Assert.Null(result);
        }
    }

    [Fact]
    public void Counts_are_summed_over_files_and_old_files_are_ignored()
    {
        using var temp = new TempFolder();
        temp.Write("a/one.trx", GateFactsCollectorTests.Trx(10, 2, failed: 1));
        temp.Write("b/two.trx", GateFactsCollectorTests.Trx(5, 0));
        var old = temp.Write("old.trx", GateFactsCollectorTests.Trx(100, 50));
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-1));
        temp.Write("notes.txt", "Passed!  - Failed: 0, Passed: 1, Skipped: 0, Total: 1");

        var counts = TrxTestCounts.Read(temp.Path, DateTime.UtcNow.AddMinutes(-5));

        Assert.Equal(new TrxCounts(2, 15, 2, 1), counts);
        Assert.True(counts.Found);
    }

    [Fact]
    public void Missing_folder_or_no_files_is_not_found()
    {
        using var temp = new TempFolder();
        Assert.False(TrxTestCounts.Read(temp.Path, DateTime.MinValue).Found);
        Assert.False(TrxTestCounts.Read(temp.Combine("missing"), DateTime.MinValue).Found);
    }

    private static string Results(params string[] names) =>
        $"""
        <TestRun><Results>{string.Concat(names.Select(n => $"<UnitTestResult testName='{n}' outcome='Passed' />"))}</Results>
        <ResultSummary><Counters total="{names.Length}" /></ResultSummary></TestRun>
        """;

    [Fact]
    public void Test_names_of_one_file_are_listed_without_theory_arguments()
    {
        using var temp = new TempFolder();
        temp.Write("one.trx", Results("N.A.First", "N.A.Theory(x: 1)", "N.A.Theory(x: 2)"));

        Assert.Equal(["N.A.First", "N.A.Theory"], TrxTestCounts.TestNames(temp.Path, DateTime.MinValue)!);
    }

    [Fact]
    public void Test_names_of_several_files_are_joined_and_a_duplicate_counts_once()
    {
        using var temp = new TempFolder();
        temp.Write("a/one.trx", Results("N.A.Same", "N.A.Same", "N.A.First"));
        temp.Write("b/two.trx", Results("N.A.Same", "N.B.Second"));

        Assert.Equal(["N.A.First", "N.A.Same", "N.B.Second"], TrxTestCounts.TestNames(temp.Path, DateTime.MinValue)!);
    }

    [Fact]
    public void A_short_test_name_gets_the_class_of_its_definition()
    {
        using var temp = new TempFolder();
        temp.Write("ms.trx", """
            <TestRun>
              <Results><UnitTestResult testId="1" testName="Adds" /><UnitTestResult testId="2" testName="Adds" /></Results>
              <TestDefinitions>
                <UnitTest id="1"><TestMethod className="N.CalcTests" name="Adds" /></UnitTest>
                <UnitTest id="2"><TestMethod className="N.SumTests, Some.Assembly" name="Adds" /></UnitTest>
              </TestDefinitions>
              <ResultSummary><Counters total="2" /></ResultSummary>
            </TestRun>
            """);

        Assert.Equal(["N.CalcTests.Adds", "N.SumTests.Adds"], TrxTestCounts.TestNames(temp.Path, DateTime.MinValue)!);
    }

    [Fact]
    public void Test_names_of_an_empty_or_missing_folder_are_unknown()
    {
        using var temp = new TempFolder();

        Assert.Null(TrxTestCounts.TestNames(temp.Path, DateTime.MinValue));
        Assert.Null(TrxTestCounts.TestNames(temp.Combine("missing"), DateTime.MinValue));
    }

    [Fact]
    public void Broken_trx_throws_so_the_caller_fails_closed()
    {
        using var temp = new TempFolder();
        temp.Write("bad.trx", "<TestRun><ResultSummary /></TestRun>");
        temp.Write("worse.trx", "not xml");

        Assert.Throws<InvalidDataException>(() => TrxTestCounts.ReadFile(temp.Combine("bad.trx")));
        Assert.Throws<InvalidDataException>(() => TrxTestCounts.ReadFile(temp.Combine("worse.trx")));
    }
}
