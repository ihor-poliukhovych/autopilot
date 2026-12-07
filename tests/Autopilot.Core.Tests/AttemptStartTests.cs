using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Process;
using Autopilot.Core.Runs;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0059: where an attempt starts after a rewrite, which files a kept branch may carry, and a red base.</summary>
public sealed class AttemptStartTests : IDisposable
{
    private const string Branch = "autopilot/001";
    private const string Attempt1 = "autopilot/001-attempt-1";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly StringWriter _log = new();
    private GitClient _git = null!;

    private string Root => Path.Combine(_dir, "repo");

    private string Worktrees => Path.Combine(_dir, "wt");

    private string RunFolder => ProjectPaths.RunFolder(Root, "001");

    private string TaskFile => Path.Combine(Root, ".autopilot", "tasks", "001-a.md");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        for (var attempt = 1; attempt <= 5 && Directory.Exists(_dir); attempt++)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(_dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(200 * attempt); // pause-allowed: retry while Windows lets go of a temporary folder
            }
        }
    }

    private sealed class PassingFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "log"), evidence));
    }

    private sealed class Agent(Func<AgentRunRequest, AgentRunResult> respond) : IAgentRunner
    {
        public AgentCapabilities Capabilities => AgentCapabilities.None;

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct) => Task.FromResult(respond(request));
    }

    private static AgentRunResult Answer(object structured) =>
        new(true, "done", JsonSerializer.SerializeToElement(structured), 3, TokenUsage.Zero, TimeSpan.FromSeconds(1), "m", null);

    private static AgentRunResult Implemented() => Answer(new { summary = "s", testsThatProveIt = new[] { "t" }, doubts = Array.Empty<string>() });

    private static void Write(string folder, string path, string text)
    {
        var file = Path.Combine(folder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private async Task<string> GitAsync(params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, Root);
        Assert.True(result.Succeeded, result.Output);
        return result.StandardOutput.Trim();
    }

    private static string GitIn(string folder, params string[] args)
    {
        var result = ProcessRunner.RunAsync("git", args, folder).GetAwaiter().GetResult();
        return result.StandardOutput.Trim();
    }

    private async Task InitAsync(string taskText = "# A\nDo A.\n", bool withProjects = false)
    {
        Directory.CreateDirectory(Path.Combine(Root, ".autopilot", "tasks"));
        _git = new GitClient(Root);
        foreach (var args in new[] { new[] { "init", "--quiet", "-b", "main" }, ["config", "core.longpaths", "true"], ["config", "user.name", "Autopilot Tests"], ["config", "user.email", "tests@localhost"] })
        {
            await GitAsync(args);
        }

        File.WriteAllText(Path.Combine(Root, ".gitignore"), ".autopilot/out/\n");
        File.WriteAllText(TaskFile, taskText);
        Write(Root, "src/shared.txt", "base\n");
        Write(Root, "docs/shared.md", "base\n");
        if (withProjects)
        {
            // src/App.csproj owns src/shared.txt; App.Tests and Other.Tests are the two test projects.
            const string plain = "<Project Sdk=\"Microsoft.NET.Sdk\" />";
            const string tests = "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"1\" /><ProjectReference Include=\"{0}\" /></ItemGroup></Project>";
            Write(Root, "src/App.csproj", plain);
            Write(Root, "src/Other/Other.csproj", plain);
            Write(Root, "tests/App.Tests/App.Tests.csproj", string.Format(System.Globalization.CultureInfo.InvariantCulture, tests, "..\\..\\src\\App.csproj"));
            Write(Root, "tests/Other.Tests/Other.Tests.csproj", string.Format(System.Globalization.CultureInfo.InvariantCulture, tests, "..\\..\\src\\Other\\Other.csproj"));
        }

        await _git.CommitAllAsync(Root, "initial");
    }

    private static AutopilotConfig Config(string? test = null) => new()
    {
        WritablePaths = ["src/**", "docs/**"],
        Commands = new CommandsConfig { Build = "build", Test = test ?? "test" },
    };

    private AutopilotPipeline Pipeline(Func<AgentRunRequest, AgentRunResult> implement, Func<string, string, SliceCommandResult>? check = null, AutopilotConfig? config = null)
    {
        _log.GetStringBuilder().Clear();
        return new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = Root,
            Config = config ?? Config(),
            WorkItems = new LocalWorkItemSource(Root),
            Runner = new Agent(request => request.Role switch
            {
                AgentRole.Triage => Answer(new { label = "agent-ready", reason = "ok", acceptanceCriteria = new[] { "A" }, risk = "low" }),
                AgentRole.Implementer => implement(request),
                _ => Answer(new { verdict = "approve", findings = Array.Empty<string>() }),
            }),
            Publisher = new LocalPublisher(Root),
            Git = _git,
            Facts = new PassingFacts(),
            WorktreeRoot = Worktrees,
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
            RunSliceCommand = (command, folder, _) => Task.FromResult(check?.Invoke(command, folder) ?? new SliceCommandResult(true, "ok")),
            Log = _log,
        });
    }

    // The first attempt: it writes the files, is stopped, and its work is kept as autopilot/001-attempt-1.
    private async Task KeepAttemptAsync(params (string Path, string Text)[] files)
    {
        var pipeline = Pipeline(r =>
        {
            foreach (var (path, text) in files)
            {
                Write(r.WorkingDirectory, path, text);
            }

            throw new OperationCanceledException();
        });
        await pipeline.TriageAsync("001", CancellationToken.None);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.ImplementAsync("001", CancellationToken.None));
        await new RunLeftovers(_git, "autopilot/", () => ["main"]).ReleaseAsync("001", CancellationToken.None);
        Assert.True(await _git.BranchExistsAsync(Attempt1));
    }

    private async Task LandOnMainAsync(string path, string text)
    {
        Write(Root, path, text);
        await _git.CommitAllAsync(Root, "another task");
    }

    [Fact]
    public async Task A_rewritten_task_starts_from_base_and_leaves_the_old_attempt_branch_unchanged()
    {
        await InitAsync();
        await KeepAttemptAsync(("src/old-loader.txt", "old code\n"));
        var keptHead = await GitAsync("rev-parse", Attempt1);
        await LandOnMainAsync("src/other.txt", "other\n");
        var mainHead = await GitAsync("rev-parse", "main");

        // The pool master rewrote the task as a simpler one with a fresh budget.
        File.WriteAllText(TaskFile, "# A simpler\nWrite one docs file.\n");
        FreshStart.Mark(RunFolder, "rewritten");
        string? sawOldCode = null;
        string? startedAt = null;
        var pipeline = Pipeline(r =>
        {
            sawOldCode = File.Exists(Path.Combine(r.WorkingDirectory, "src", "old-loader.txt")).ToString();
            startedAt = GitIn(r.WorkingDirectory, "rev-parse", "HEAD");
            Write(r.WorkingDirectory, "src/new.txt", "new\n");
            return Implemented();
        });
        await pipeline.TriageAsync("001", CancellationToken.None);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal("False", sawOldCode);
        Assert.Equal(mainHead, startedAt);
        Assert.Equal(keptHead, await GitAsync("rev-parse", Attempt1));
        Assert.False(await _git.IsAncestorAsync(keptHead, Branch));
        Assert.Equal(string.Empty, await GitAsync("log", "--format=%H", $"main..{Branch}", "--grep=unfinished"));
        Assert.Contains("stay unchanged as a reference", _log.ToString(), StringComparison.Ordinal);
        Assert.False(FreshStart.IsMarked(RunFolder));
    }

    [Fact]
    public async Task Without_a_rewrite_the_attempt_still_continues_the_kept_branch()
    {
        await InitAsync();
        await KeepAttemptAsync(("src/old-loader.txt", "old code\n"));
        string? sawOldCode = null;
        var pipeline = Pipeline(r =>
        {
            sawOldCode = File.Exists(Path.Combine(r.WorkingDirectory, "src", "old-loader.txt")).ToString();
            Write(r.WorkingDirectory, "src/new.txt", "new\n");
            return Implemented();
        });

        await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal("True", sawOldCode);
        Assert.Contains("continued from attempt 1", _log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_marker_with_the_same_text_is_ignored_and_removed()
    {
        await InitAsync();
        await KeepAttemptAsync(("src/old-loader.txt", "old code\n"));
        FreshStart.Mark(RunFolder, "rewritten");
        string? sawOldCode = null;
        var pipeline = Pipeline(r =>
        {
            sawOldCode = File.Exists(Path.Combine(r.WorkingDirectory, "src", "old-loader.txt")).ToString();
            Write(r.WorkingDirectory, "src/new.txt", "new\n");
            return Implemented();
        });

        await pipeline.ImplementAsync("001", CancellationToken.None);

        // The text did not change after the last attempt (the checkpoint's hash is the same), so the kept branch is continued.
        Assert.Equal("True", sawOldCode);
        Assert.False(FreshStart.IsMarked(RunFolder));
    }

    [Fact]
    public async Task A_kept_branch_with_files_outside_the_task_paths_is_rebuilt_instead_of_merged()
    {
        await InitAsync("# A\nDo A.\nPaths: docs/**\n");
        await KeepAttemptAsync(("src/loader.txt", "old code\n"), ("docs/note.md", "the note\n"));
        var keptHead = await GitAsync("rev-parse", Attempt1);
        await LandOnMainAsync("src/other.txt", "other\n");
        var mainHead = await GitAsync("rev-parse", "main");

        string? sawLoader = null;
        string? sawNote = null;
        string? merges = null;
        string? onBase = null;
        var pipeline = Pipeline(r =>
        {
            sawLoader = File.Exists(Path.Combine(r.WorkingDirectory, "src", "loader.txt")).ToString();
            sawNote = File.Exists(Path.Combine(r.WorkingDirectory, "docs", "note.md")).ToString();
            merges = GitIn(r.WorkingDirectory, "rev-list", "--merges", "HEAD", $"^{mainHead}");
            onBase = GitIn(r.WorkingDirectory, "merge-base", "HEAD", mainHead);
            Write(r.WorkingDirectory, "docs/more.md", "more\n");
            return Implemented();
        });

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal("False", sawLoader);
        Assert.Equal("True", sawNote);
        Assert.Equal(string.Empty, merges);
        Assert.Equal(mainHead, onBase);
        Assert.Equal(keptHead, await GitAsync("rev-parse", Attempt1));
        var changed = await GitAsync("diff", "--name-only", "main", Branch);
        Assert.Equal(["docs/more.md", "docs/note.md"], changed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var log = _log.ToString();
        Assert.Contains("Dropped: src/loader.txt", log, StringComparison.Ordinal);
        Assert.DoesNotContain("merged with main", log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_rebuild_keeps_the_tasks_own_spec_mockup_and_drops_another_tasks()
    {
        // Task 856: the Spec step commits docs/design/task-001-mockup.html; Paths names only src/**.
        await InitAsync("# A\nDo A.\nPaths: src/**\n");
        await KeepAttemptAsync(
            ("src/a.txt", "a\n"),
            ("docs/design/task-001-mockup.html", "<p>mockup</p>\n"),
            ("docs/design/task-002-mockup.html", "<p>other</p>\n"));
        await LandOnMainAsync("src/other.txt", "other\n");

        var result = await Pipeline(_ => Implemented()).ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        var changed = await GitAsync("diff", "--name-only", "main", Branch);
        Assert.Equal(["docs/design/task-001-mockup.html", "src/a.txt"], changed.Split('\n',StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        Assert.Contains("Dropped: docs/design/task-002-mockup.html", _log.ToString(), StringComparison.Ordinal);
    }

    // The kept branch changed src/shared.txt, main changed it too: the conflict is resolved, then the tests run.
    private async Task<(AutopilotPipeline Pipeline, List<string> Folders)> ConflictPipelineAsync(bool baseFails)
    {
        await InitAsync();
        await KeepAttemptAsync(("src/shared.txt", "task\n"));
        await LandOnMainAsync("src/shared.txt", "other\n");
        var folders = new List<string>();
        var pipeline = Pipeline(
            r =>
            {
                if (r.Prompt.Contains("## Files with conflicts", StringComparison.Ordinal))
                {
                    Write(r.WorkingDirectory, "src/shared.txt", "other and task\n");
                }

                return Implemented();
            },
            (command, folder) =>
            {
                if (!command.StartsWith("test", StringComparison.Ordinal))
                {
                    return new SliceCommandResult(true, "ok");
                }

                lock (folders) { folders.Add(folder); }
                var onBase = folder.EndsWith("-base-check", StringComparison.Ordinal);
                return onBase && !baseFails ? new SliceCommandResult(true, "ok") : new SliceCommandResult(false, "  Failed Some.Web.WidgetFormTests.Loads_the_form [2 ms]\n");
            });
        return (pipeline, folders);
    }

    [Fact]
    public async Task Failures_only_in_untouched_tests_that_fail_the_same_on_base_park_the_task_as_base_red()
    {
        var (pipeline, folders) = await ConflictPipelineAsync(baseFails: true);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.True(result.Outcome == ImplementOutcome.Failed, _log.ToString());
        Assert.NotNull(result.BaseRedReason);
        Assert.Contains("The base is red", result.BaseRedReason, StringComparison.Ordinal);
        Assert.Contains("WidgetFormTests", result.BaseRedReason, StringComparison.Ordinal);
        Assert.Contains(folders, f => f.EndsWith("-base-check", StringComparison.Ordinal));
        // No attempt was used: the kept branch stays, and no new branch is left behind.
        Assert.True(await _git.BranchExistsAsync(Attempt1));
        Assert.False(await _git.BranchExistsAsync(Branch));
        Assert.False(Directory.Exists(Path.Combine(Worktrees, "001-base-check")));
    }

    [Fact]
    public async Task Failures_in_untouched_tests_that_pass_on_base_count_as_before()
    {
        var (pipeline, folders) = await ConflictPipelineAsync(baseFails: false);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Null(result.BaseRedReason);
        Assert.Contains(folders, f => f.EndsWith("-base-check", StringComparison.Ordinal));
        Assert.Contains("After a merge conflict with main was resolved, the test command failed", _log.ToString(), StringComparison.Ordinal);
    }

    // A conflict in `path` between the kept branch and main is resolved, then the checks run with gate.scope "affected" (ADR 0071).
    private async Task<List<string>> CommandsAfterConflictAsync(string path, string scope)
    {
        await InitAsync(withProjects: true);
        await KeepAttemptAsync((path, "task\n"));
        await LandOnMainAsync(path, "other\n");
        var commands = new List<string>();
        var config = Config("dotnet test") with { Gate = new GateConfig { Scope = scope } };
        var pipeline = Pipeline(
            r =>
            {
                if (r.Prompt.Contains("## Files with conflicts", StringComparison.Ordinal))
                {
                    Write(r.WorkingDirectory, path, "other and task\n");
                }

                return Implemented();
            },
            (command, _) =>
            {
                lock (commands) { commands.Add(command); }
                return new SliceCommandResult(true, "ok");
            },
            config);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.True(result.Outcome == ImplementOutcome.Published, _log.ToString());
        return commands;
    }

    [Fact]
    public async Task With_scope_affected_the_test_step_after_a_resolved_conflict_runs_only_the_picked_test_project()
    {
        var commands = await CommandsAfterConflictAsync("src/shared.txt", "affected");

        var tests = commands.Where(c => c.StartsWith("dotnet test", StringComparison.Ordinal)).ToList();
        Assert.Contains(tests, c => c.Contains("\"tests/App.Tests/App.Tests.csproj\"", StringComparison.Ordinal) && c.Contains("--no-build", StringComparison.Ordinal));
        Assert.DoesNotContain(tests, c => c.Contains("Other.Tests", StringComparison.Ordinal));
        Assert.Contains("after the merge: gate scope: affected (1 of 2 test projects", _log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_scope_affected_a_docs_only_conflict_runs_the_build_and_skips_the_test_command()
    {
        var commands = await CommandsAfterConflictAsync("docs/shared.md", "affected");

        Assert.Contains("build", commands);
        Assert.DoesNotContain(commands, c => c.StartsWith("dotnet test", StringComparison.Ordinal));
        Assert.Contains("tests skipped: only documentation changed", _log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_scope_full_the_test_step_after_a_resolved_conflict_runs_the_configured_command_unchanged()
    {
        var commands = await CommandsAfterConflictAsync("docs/shared.md", "full");

        var tests = commands.Where(c => c.StartsWith("dotnet test", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(tests);
        Assert.All(tests, c => Assert.DoesNotContain(".csproj", c, StringComparison.Ordinal));
    }

    [Fact]
    public void Failed_test_names_are_read_and_matched_to_touched_files()
    {
        var names = FailedTestNames.Parse("  Passed A.B.One [1 ms]\n  Failed Some.Web.SetupFormTests.Loads [2 ms]\nFailed!  - Failed: 1, Passed: 1\n  FAIL src/pipelinechoice.test.js\n");

        Assert.Equal(["Some.Web.SetupFormTests.Loads", "src/pipelinechoice.test.js"], names);
        Assert.True(FailedTestNames.InTouchedFile("Some.Web.SetupFormTests.Loads", ["src/SetupForm.cs"]));
        Assert.False(FailedTestNames.InTouchedFile("Some.Web.SetupFormTests.Loads", ["docs/audit.md"]));
    }
}
