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

/// <summary>ADR 0086: where an attempt starts after a rewrite, which files a kept branch may carry, and a red base.</summary>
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

    private static AgentRunResult ReviewerAnswer(Action? reviewed)
    {
        reviewed?.Invoke();
        return Answer(new { verdict = "approve", findings = Array.Empty<string>() });
    }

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
        _git = new GitClient(Root);
        var files = new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            [".autopilot/tasks/001-a.md"] = taskText,
            ["src/shared.txt"] = "base\n",
            ["docs/shared.md"] = "base\n",
        };
        if (withProjects)
        {
            // src/App.csproj owns src/shared.txt; App.Tests and Other.Tests are the two test projects.
            const string plain = "<Project Sdk=\"Microsoft.NET.Sdk\" />";
            const string tests = "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"1\" /><ProjectReference Include=\"{0}\" /></ItemGroup></Project>";
            files["src/App.csproj"] = plain;
            files["src/Other/Other.csproj"] = plain;
            files["tests/App.Tests/App.Tests.csproj"] = string.Format(System.Globalization.CultureInfo.InvariantCulture, tests, "..\\..\\src\\App.csproj");
            files["tests/Other.Tests/Other.Tests.csproj"] = string.Format(System.Globalization.CultureInfo.InvariantCulture, tests, "..\\..\\src\\Other\\Other.csproj");
        }

        // The repository is copied from a template built once per test host for these files.
        Autopilot.TestSupport.RepoTemplates.CopyFolder(await Autopilot.TestSupport.RepoTemplates.GetAsync(files), Root);
    }

    private static AutopilotConfig Config(string? test = null) => new()
    {
        WritablePaths = ["src/**", "docs/**"],
        Commands = new CommandsConfig { Build = "build", Test = test ?? "test" },
    };

    private AutopilotPipeline Pipeline(Func<AgentRunRequest, AgentRunResult> implement, Func<string, string, SliceCommandResult>? check = null, AutopilotConfig? config = null, Action? reviewed = null)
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
                _ => ReviewerAnswer(reviewed),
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
    public async Task The_rebuild_keeps_a_red_test_file_outside_the_task_paths_and_drops_only_the_outside_file()
    {
        const string before = "[Fact] void Old() { Assert.True(true); }\n";
        const string after = before + "[Fact] void Added() { Assert.True(true); }\n";
        await InitAsync("# A\nDo A.\nPaths: src/**\n");
        await LandOnMainAsync("tests/SomeTests.cs", before);
        await KeepAttemptAsync(("src/loader.txt", "code\n"), ("tests/SomeTests.cs", after), ("docs/outside.md", "outside\n"));
        await LandOnMainAsync("src/other.txt", "other\n");
        await new RedTestSnapshot([new("tests/SomeTests.cs", after)]).SaveAsync(RunFolder, CancellationToken.None);

        var result = await Pipeline(_ => Implemented()).ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(after, (await GitAsync("show", $"{Branch}:tests/SomeTests.cs")).Replace("\r", string.Empty, StringComparison.Ordinal) + "\n");
        var changed = await GitAsync("diff", "--name-only", "main", Branch);
        Assert.Equal(["src/loader.txt", "tests/SomeTests.cs"], changed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var log = _log.ToString();
        Assert.Contains("Dropped: docs/outside.md.", log, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(RunFolder, AutopilotPipeline.RebuildDroppedRedFileName)));
    }

    [Fact]
    public async Task The_rebuild_records_a_red_file_that_the_kept_branch_had_and_the_rebuilt_one_lacks()
    {
        await InitAsync("# A\nDo A.\nPaths: src/**\n");
        await LandOnMainAsync("tests/Old.cs", "[Fact] void A() { Assert.True(true); }\n");
        await KeepAttemptAsync(("src/loader.txt", "code\n"), ("docs/outside.md", "outside\n"));
        await GitAsync("rm", "tests/Old.cs");
        await _git.CommitAllAsync(Root, "main removes the file");
        await LandOnMainAsync("src/other.txt", "other\n");
        await new RedTestSnapshot([new("tests/Old.cs", "[Fact] void A() { Assert.True(true); }\n")]).SaveAsync(RunFolder, CancellationToken.None);

        await Pipeline(_ => Implemented()).ImplementAsync("001", CancellationToken.None);

        Assert.Contains("tests/Old.cs", await File.ReadAllTextAsync(Path.Combine(RunFolder, AutopilotPipeline.RebuildDroppedRedFileName)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("mv", "tests/Old.cs", "tests/New.cs")]
    [InlineData("rm", "tests/Old.cs", null)]
    public async Task The_rebuild_is_not_blamed_for_a_red_file_that_the_kept_branch_itself_renamed_or_deleted(string verb, string path, string? target)
    {
        await InitAsync("# A\nDo A.\nPaths: src/**\n");
        await LandOnMainAsync("tests/Old.cs", "[Fact] void A() { Assert.True(true); }\n");
        await KeepAttemptAsync(("src/loader.txt", "code\n"), ("docs/outside.md", "outside\n"));
        await GitAsync("checkout", Attempt1);
        await GitAsync(target is null ? [verb, path] : [verb, path, target]);
        await _git.CommitAllAsync(Root, "the implementer moves or removes the test");
        await GitAsync("checkout", "main");
        await LandOnMainAsync("src/other.txt", "other\n");
        await new RedTestSnapshot([new("tests/Old.cs", "[Fact] void A() { Assert.True(true); }\n")]).SaveAsync(RunFolder, CancellationToken.None);

        await Pipeline(_ => Implemented()).ImplementAsync("001", CancellationToken.None);

        Assert.Contains("Dropped: docs/outside.md", _log.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(RunFolder, AutopilotPipeline.RebuildDroppedRedFileName)));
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

    private const string Seven = "one\ntwo\nthree\nfour\nfive\nsix\nseven\n";

    [Fact]
    public async Task A_rebuild_re_applies_only_the_tasks_own_diff_and_keeps_what_main_changed_meanwhile()
    {
        await InitAsync("# A\nDo A.\nPaths: docs/**\n");
        await LandOnMainAsync(".gitattributes", "docs/adr/README.md merge=union\n");
        await LandOnMainAsync("docs/a.md", Seven);
        await LandOnMainAsync("docs/adr/README.md", "| 0001 | first |\n| 0002 | second |\n| 0003 | third |\n| 0004 | fourth |\n| 0005 | fifth |\n| 0006 | sixth |\n");
        await KeepAttemptAsync(("src/loader.txt", "old code\n"), ("docs/a.md", Seven + "task line\n"),
            ("docs/adr/README.md", "| 0001 | first |\n| 0002 | second |\n| 0003 | third |\n| 0004 | fourth |\n| 0005 | fifth |\n| 0006 | sixth |\n| 0240 | task row |\n"));
        // Main moves on: a line in the same file, a new file, and two index rows in the middle of the index.
        Write(Root, "docs/a.md", Seven.Replace("one\n", "one\nmain line\n", StringComparison.Ordinal));
        Write(Root, "docs/b.md", "b from main\n");
        await _git.CommitAllAsync(Root, "another task");
        Write(Root, "docs/adr/README.md", "| 0001 | first |\n| 0002 | second |\n| 0003 | third |\n| 0004 | fourth |\n| 0005 | fifth |\n| 0006 | sixth |\n| 0238 | main one |\n| 0239 | main two |\n");
        await _git.CommitAllAsync(Root, "two more rows");

        var result = await Pipeline(_ => Implemented()).ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Contains("Dropped: src/loader.txt", _log.ToString(), StringComparison.Ordinal);
        Assert.Equal("one\nmain line\ntwo\nthree\nfour\nfive\nsix\nseven\ntask line\n", (await GitAsync("show", $"{Branch}:docs/a.md")).Replace("\r", string.Empty, StringComparison.Ordinal) + "\n");
        Assert.Equal("b from main", await GitAsync("show", $"{Branch}:docs/b.md"));
        var index = await GitAsync("show", $"{Branch}:docs/adr/README.md");
        Assert.Contains("0238 | main one", index, StringComparison.Ordinal);
        Assert.Contains("0239 | main two", index, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(index, "task row"));
        var removed = (await GitAsync("diff", "main", Branch)).Split('\n').Where(l => l.StartsWith('-') && !l.StartsWith("---", StringComparison.Ordinal));
        Assert.Empty(removed);
        var changed = await GitAsync("diff", "--name-only", "main", Branch);
        Assert.Equal(["docs/a.md", "docs/adr/README.md"], changed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    [Fact]
    public async Task A_rebuilt_head_that_deletes_lines_main_added_is_a_defect_before_any_review()
    {
        await InitAsync("# A\nDo A.\nPaths: docs/**\n");
        await LandOnMainAsync("docs/a.md", Seven);
        await KeepAttemptAsync(("src/loader.txt", "old code\n"), ("docs/note.md", "the note\n"));
        await LandOnMainAsync("docs/a.md", Seven.Replace("one\n", "one\nmain line\n", StringComparison.Ordinal));
        var reviews = 0;
        var pipeline = Pipeline(r =>
        {
            Write(r.WorkingDirectory, "docs/a.md", Seven);
            return Implemented();
        }, reviewed: () => reviews++);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains("docs/a.md", result.Message, StringComparison.Ordinal);
        Assert.Contains("Pipeline defect", result.Message, StringComparison.Ordinal);
        Assert.Equal(0, reviews);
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
