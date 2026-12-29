using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Repo = Autopilot.Core.Tests.Pipeline.GreenTestStepTests.Repo;
using Agent = Autopilot.Core.Tests.Pipeline.GreenTestStepTests.ScriptedAgent;

namespace Autopilot.Core.Tests.Pipeline;

/// <summary>A red test the red-test step created outside the task's paths, through the whole pipeline and the real merge gate.</summary>
public sealed class RedTestTaskPathsTests
{
    private const string Rule = "scope.task-paths";
    private const string Red = "tests/NewTests.cs";
    private const string Old = "tests/CalcTests.cs";
    private const string Text = "public class NewTests\n{\n    [Fact]\n    public void Add()\n    {\n        Assert.Equal(5, Calc.Add(2, 3));\n    }\n}\n";

    private static readonly AutopilotConfig Config = new()
    {
        Commands = new CommandsConfig { Build = "fake build", Test = "fake test" },
        WritablePaths = ["src/**", "tests/**", "other/**"],
    };

    // Real changes from git, faked build and tests.
    private sealed class Facts(GitClient git, Func<bool> passes) : IGateFactsCollector
    {
        public async Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            new(await git.GetChangesAsync(baseCommit, headCommit, ct), new TestFacts(true, passes(), 1, 2, 0, "log"), evidence);
    }

    private sealed class Run : IDisposable
    {
        public Repo Repo { get; } = new();
        public Action<string> Implement { get; set; } = Calc;
        public Action<string> WriteRed { get; set; } = w => Write(w, Red, Text);
        public string[] Doubts { get; set; } = [];
        public bool TestsPass { get; set; } = true;
        public AutopilotConfig Settings { get; set; } = Config;
        public bool RedStep { get; set; } = true;
        public Action NewWorktree { get; set; } = () => { };
        public List<GateDecision> Decisions { get; } = [];
        public List<Evidence?> Judged { get; } = [];

        public string RunFolder => ProjectPaths.RunFolder(Repo.Root, "001");

        public async Task<Run> InitAsync()
        {
            await Repo.InitAsync(new Dictionary<string, string>
            {
                [".gitignore"] = ".autopilot/out/\n",
                ["src/Calc.cs"] = "public static class Calc { }\n",
                [Old] = Text.Replace("NewTests", "CalcTests", StringComparison.Ordinal),
            });
            Repo.Write(".autopilot/tasks/001-add.md", "# Add numbers\nCalc.Add(a, b) should return a + b.\nPaths: src/**\n");
            await Pipeline().TriageAsync("001", CancellationToken.None);
            return this;
        }

        /// <summary>A new pipeline object every time, as after a restart: only the repository and the run folder stay.</summary>
        public AutopilotPipeline Pipeline()
        {
            var runner = new Agent(request =>
            {
                switch (request.Role)
                {
                    case AgentRole.Triage:
                        return Agent.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "Add(2, 3) returns 5" }, risk = "low" });
                    case AgentRole.RedTest:
                        WriteRed(request.WorkingDirectory);
                        return Agent.Answer(new { summary = "Red.", testsThatProveIt = new[] { "NewTests.Add" }, doubts = Array.Empty<string>() });
                    case AgentRole.Implementer:
                        Implement(request.WorkingDirectory);
                        return Agent.Answer(new { summary = "Added.", testsThatProveIt = new[] { "NewTests.Add" }, doubts = Doubts });
                    default:
                        return Agent.Answer(new { verdict = "approve", findings = Array.Empty<string>() });
                }
            });
            var workspace = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
            return new AutopilotPipeline(new AutopilotPipelineOptions
            {
                ProjectRoot = Repo.Root,
                Config = Settings,
                WorkItems = new LocalWorkItemSource(Repo.Root),
                Runner = runner,
                Publisher = new LocalPublisher(Repo.Root),
                Git = Repo.Git,
                Facts = new Facts(Repo.Git, () => TestsPass),
                WorktreeRoot = Repo.WorktreeRoot,
                EvaluateGate = (input, config) =>
                {
                    var decision = MergeGate.Evaluate(input, config);
                    Decisions.Add(decision);
                    Judged.Add(input.Evidence);
                    return decision;
                },
                ResolvePipeline = config =>
                {
                    var simple = PipelineRegistry.Resolve(config);
                    return simple with
                    {
                        Stages = RedStep
                            ? [.. simple.Stages.Take(2), new PipelineStage("test-first", "Test first", [new PipelineStep("red-test", "Red test"), new PipelineStep("fix", "Fix")]), .. simple.Stages.Skip(3)]
                            : simple.Stages,
                    };
                },
                RunWorktreeBuild = (_, _, _) =>
                {
                    NewWorktree();
                    return Task.FromResult(new SliceCommandResult(true, "ok"));
                },
                RunSliceCommand = (_, _, _) => Task.FromResult(new SliceCommandResult(false, "failed")),
            })
            {
                AgentRunRecorder = new AgentRunRecorder(new AgentRunStore(new Autopilot.Core.Workspace.Workspace(workspace), "demo")),
            };
        }

        public Task<ImplementResult> ImplementAsync() => Pipeline().ImplementAsync("001", CancellationToken.None);

        public string? TaskPathsFinding => Decisions[^1].Findings.SingleOrDefault(f => f.RuleId == Rule)?.Message;

        public void Dispose() => Repo.Dispose();
    }

    private static void Git(string folder, params string[] arguments) =>
        GitClient.RunAsync(folder, ["-c", "user.name=a", "-c", "user.email=a@example.com", "-c", "commit.gpgsign=false", .. arguments]).GetAwaiter().GetResult();

    // Another task's file at the path of the red test, merged into main while this task runs.
    private const string Helper = "public static class Helper\n{\n    public const int Five = 5;\n}\n";

    private static void MergeHelperIntoMain(Repo repo, string path = Red, bool more = true)
    {
        repo.Write(path, Helper);
        Git(repo.Root, "add", path);
        if (more)
        {
            repo.Write("src/Other.cs", "// more of the other task\n");
            Git(repo.Root, "add", "src/Other.cs");
        }

        Git(repo.Root, "commit", "-m", "other task");
    }

    private static void Write(string root, string path, string content)
    {
        var full = Path.Combine([root, .. path.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private static void Calc(string worktree) =>
        Write(worktree, "src/Calc.cs", "public static class Calc { public static int Add(int a, int b) => a + b; }\n");

    [Fact]
    public async Task An_untouched_red_test_outside_the_task_paths_is_not_reported_and_the_warning_names_it()
    {
        using var run = await new Run().InitAsync();

        var result = await run.ImplementAsync();

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Null(run.TaskPathsFinding);
        Assert.Contains(run.Decisions[^1].Warnings, w => w.RuleId == MergeGate.RedTestPathsRule && w.Message.Contains(Red, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_implementers_change_to_the_red_test_is_reported()
    {
        using var run = await new Run().InitAsync();
        run.Implement = w =>
        {
            Calc(w);
            Write(w, Red, "using System;\n" + Text);
        };
        run.Doubts = [$"{Red}: added a missing using (compile error)"];

        await run.ImplementAsync();

        Assert.Contains(Red, run.TaskPathsFinding, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("other/Helper.cs")]
    [InlineData("tests/newtests.cs")]
    [InlineData("tests/MoreTests.cs")]
    public async Task Another_file_of_the_implementer_outside_the_task_paths_is_reported_alone(string other)
    {
        // Where the file system ignores case, this is the red test itself, not another file.
        if ((OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) && string.Equals(other, Red, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        using var run = await new Run().InitAsync();
        run.Implement = w =>
        {
            Calc(w);
            Write(w, other, Text);
        };

        await run.ImplementAsync();

        Assert.Contains(other, run.TaskPathsFinding, StringComparison.Ordinal);
        Assert.DoesNotContain(Red, run.TaskPathsFinding, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_test_that_was_there_before_the_red_step_stays_reported()
    {
        using var run = await new Run().InitAsync();
        run.WriteRed = w => Write(w, Old, Text.Replace("NewTests", "CalcTests", StringComparison.Ordinal) + "// one more\n");

        await run.ImplementAsync();

        Assert.Contains(Old, run.TaskPathsFinding, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_red_commit_message_written_by_the_implementer_vouches_for_nothing()
    {
        using var run = await new Run().InitAsync();
        run.WriteRed = _ => { };
        run.Implement = w =>
        {
            Calc(w);
            Write(w, Red, Text);
            Write(w, RedTestFiles.FileName, "{\"commit\":\"HEAD\",\"files\":[]}");
            GitClient.RunAsync(w, ["add", "-A"]).GetAwaiter().GetResult();
            GitClient.RunAsync(w, ["-c", "user.name=a", "-c", "user.email=a@example.com", "commit", "-m", "#001 test: add failing tests"]).GetAwaiter().GetResult();
        };

        await run.ImplementAsync();

        Assert.Contains(Red, run.TaskPathsFinding, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{}")]
    public async Task A_missing_or_unreadable_record_keeps_the_finding(string? content)
    {
        using var run = await new Run().InitAsync();
        run.Implement = w =>
        {
            Calc(w);
            var record = Path.Combine(run.RunFolder, RedTestFiles.FileName);
            if (content is null)
            {
                File.Delete(record);
            }
            else
            {
                File.WriteAllText(record, content);
            }
        };

        await run.ImplementAsync();

        Assert.Contains(Red, run.TaskPathsFinding, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_continued_attempt_after_a_restart_still_knows_the_red_test(bool rebuilt)
    {
        using var run = await new Run().InitAsync();
        // The first attempt is rejected: for a file outside the paths (the next one is rebuilt) or for red tests (merged).
        run.TestsPass = rebuilt;
        run.Implement = w =>
        {
            Calc(w);
            if (rebuilt)
            {
                Write(w, "other/Helper.cs", "// helper\n");
            }
        };
        Assert.Equal(ImplementOutcome.Rejected, (await run.ImplementAsync()).Outcome);
        run.Repo.Write("src/Other.cs", "// merged meanwhile\n");
        await GitClient.RunAsync(run.Repo.Root, ["add", "src/Other.cs"]);
        await GitClient.RunAsync(run.Repo.Root, ["-c", "user.name=a", "-c", "user.email=a@example.com", "commit", "-m", "other work"]);
        run.TestsPass = true;
        run.Implement = w => Write(w, "src/More.cs", "// more\n");

        var result = await run.ImplementAsync();

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Null(run.TaskPathsFinding);
        Assert.Equal([Red], run.Judged[^1]!.UnchangedRedTests);
    }

    [Fact]
    public async Task The_base_merged_in_at_the_gate_keeps_the_red_test_unreported()
    {
        using var run = await new Run().InitAsync();
        run.Implement = w =>
        {
            Calc(w);
            run.Repo.Write("src/Other.cs", "// merged meanwhile\n");
            GitClient.RunAsync(run.Repo.Root, ["add", "src/Other.cs"]).GetAwaiter().GetResult();
            GitClient.RunAsync(run.Repo.Root, ["-c", "user.name=a", "-c", "user.email=a@example.com", "commit", "-m", "other work"]).GetAwaiter().GetResult();
        };

        var result = await run.ImplementAsync();

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Null(run.TaskPathsFinding);
    }

    [Fact]
    public async Task A_red_test_that_overwrites_a_file_the_base_got_meanwhile_is_reported()
    {
        using var run = await new Run().InitAsync();
        var implemented = false;
        run.Implement = w =>
        {
            if (!implemented)
            {
                implemented = true;
                Calc(w);
                MergeHelperIntoMain(run.Repo);
                return;
            }

            // The conflict of the two new files is resolved by keeping the red one.
            Write(w, Red, Text);
        };

        await run.ImplementAsync();

        Assert.Contains(Red, run.TaskPathsFinding, StringComparison.Ordinal);
    }

    [Theory]
    // The resolver keeps only the branch's version and the base brought nothing else: there is nothing to commit.
    [InlineData(false, true)]
    // The resolver leaves the conflict markers.
    [InlineData(true, false)]
    public async Task A_red_test_whose_path_the_base_got_is_reported_when_the_merge_before_the_gate_is_undone(bool more, bool resolves)
    {
        using var run = await new Run().InitAsync();
        var implemented = false;
        run.Implement = w =>
        {
            if (!implemented)
            {
                implemented = true;
                Calc(w);
                MergeHelperIntoMain(run.Repo, more: more);
            }
            else if (resolves)
            {
                Write(w, Red, Text);
            }
        };

        await run.ImplementAsync();

        // The gate judged the old base, where the red test is a new file.
        Assert.Contains(Red, run.TaskPathsFinding, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_red_test_that_differs_only_in_case_from_a_file_of_the_base_is_reported()
    {
        using var run = await new Run().InitAsync();
        run.Implement = w =>
        {
            Calc(w);
            MergeHelperIntoMain(run.Repo, "tests/newtests.cs");
        };

        await run.ImplementAsync();

        Assert.Contains(Red, run.TaskPathsFinding, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_base_tip_that_cannot_be_read_keeps_the_finding()
    {
        using var run = await new Run().InitAsync();
        run.Implement = w =>
        {
            Calc(w);
            Git(run.Repo.Root, "branch", "-m", "main", "gone");
        };

        await run.ImplementAsync();

        Assert.Contains(Red, run.TaskPathsFinding, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_conflict_update_reports_a_red_test_that_overwrites_a_file_of_the_base()
    {
        using var run = await new Run().InitAsync();
        Assert.Equal(ImplementOutcome.Published, (await run.ImplementAsync()).Outcome);
        MergeHelperIntoMain(run.Repo);
        var worktree = Path.Combine(run.Repo.WorktreeRoot, "update");
        Git(run.Repo.Root, "worktree", "add", worktree, "autopilot/001");
        Git(worktree, "merge", "main");
        Write(worktree, Red, Text);
        Git(worktree, "add", Red);
        Git(worktree, "commit", "--no-edit");
        var gate = new PublishedMergeGate(run.Repo.Git, Config, new Facts(run.Repo.Git, () => true), new TriageStore(run.Repo.Root),
            async (id, ct) => await new LocalWorkItemSource(run.Repo.Root).GetAsync(id, ct), id => ProjectPaths.RunFolder(run.Repo.Root, id));

        var judged = await gate.JudgeAsync("001", worktree, await run.Repo.Git.GetCommitAsync("main"),
            await run.Repo.Git.GetCommitAsync("autopilot/001"), CancellationToken.None);

        Assert.Contains(Rule, judged.Failure, StringComparison.Ordinal);
        Assert.Contains(Red, judged.Failure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_clean_start_forgets_the_red_tests_of_the_attempt_before()
    {
        using var run = await new Run().InitAsync();
        run.TestsPass = false;
        Assert.Equal(ImplementOutcome.Rejected, (await run.ImplementAsync()).Outcome);
        Assert.True(File.Exists(Path.Combine(run.RunFolder, RedTestFiles.FileName)));
        // The next attempt starts from main and runs no red-test step; the implementer writes the same test again.
        run.TestsPass = true;
        run.Settings = Config with { Pool = new PoolConfig { Retry = new PoolRetryConfig { Continue = false } } };
        run.RedStep = false;
        run.Implement = w =>
        {
            Calc(w);
            Write(w, Red, Text);
        };

        await run.ImplementAsync();

        Assert.Contains(Red, run.TaskPathsFinding, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_red_test_step_removes_the_record_before_its_agent_works()
    {
        using var run = await new Run().InitAsync();
        var record = Path.Combine(run.RunFolder, RedTestFiles.FileName);
        // Written after the clean start, so only the step itself can remove it.
        run.NewWorktree = () => File.WriteAllText(record, "{\"commit\":\"old\",\"files\":[]}");
        bool? there = null;
        run.WriteRed = w =>
        {
            there = File.Exists(record);
            Write(w, Red, Text);
        };

        await run.ImplementAsync();

        Assert.False(there);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_gate_of_a_conflict_update_reads_the_same_record(bool knowsRunFolder)
    {
        using var run = await new Run().InitAsync();
        var published = await run.ImplementAsync();
        Assert.Equal(ImplementOutcome.Published, published.Outcome);
        var head = await run.Repo.Git.GetCommitAsync("autopilot/001");
        var gate = new PublishedMergeGate(run.Repo.Git, Config, new Facts(run.Repo.Git, () => true), new TriageStore(run.Repo.Root),
            async (id, ct) => await new LocalWorkItemSource(run.Repo.Root).GetAsync(id, ct),
            knowsRunFolder ? id => ProjectPaths.RunFolder(run.Repo.Root, id) : null);

        var judged = await gate.JudgeAsync("001", run.Repo.Root, await run.Repo.Git.GetCommitAsync("main"), head, CancellationToken.None);

        Assert.Equal(!knowsRunFolder, judged.Failure?.Contains(Rule, StringComparison.Ordinal) ?? false);
    }
}
