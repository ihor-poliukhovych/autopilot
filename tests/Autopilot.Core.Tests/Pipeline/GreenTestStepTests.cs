using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Process;
using Autopilot.Core.Runs;

namespace Autopilot.Core.Tests.Pipeline;

/// <summary>The fix and green-test sub-steps: the implementer works against fixed red tests and cannot weaken them.</summary>
public sealed class GreenTestStepTests
{
    private const string RedPath = "tests/CalcTests.cs";

    private const string RedText = "public class CalcTests\n{\n    [Fact]\n    public void Add()\n    {\n        Assert.Equal(5, Calc.Add(2, 3));\n    }\n}\n";

    private static readonly AutopilotConfig Config = new()
    {
        Commands = new CommandsConfig { Build = "fake build", Test = "fake test" },
        WritablePaths = ["src/**", "tests/**"],
    };

    internal sealed class PassingFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "fake log"), evidence));
    }

    internal sealed class ScriptedAgent(Func<AgentRunRequest, AgentRunResult> respond) : IAgentRunner
    {
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct) => Task.FromResult(respond(request));

        public static AgentRunResult Answer(object structured) => new(
            true, "done", JsonSerializer.SerializeToElement(structured), 3, new TokenUsage(100, 50, 10, 5), TimeSpan.FromSeconds(2), "test-model", null);
    }

    /// <summary>The fake test runner: records each command and answers from a script.</summary>
    private sealed class FakeTestRunner(Func<string, bool>? passes = null)
    {
        public List<string> Commands { get; } = [];

        public Task<SliceCommandResult> RunAsync(string command, string worktree, CancellationToken ct)
        {
            Commands.Add(command);
            var ok = passes?.Invoke(command) ?? true;
            return Task.FromResult(new SliceCommandResult(ok, ok ? "ok" : "failed"));
        }
    }

    /// <summary>A temporary git repository with one commit, deleted on dispose.</summary>
    internal sealed class Repo : IDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

        public Repo()
        {
            Root = Path.Combine(_folder, "repo");
            WorktreeRoot = Path.Combine(_folder, "worktrees");
            Directory.CreateDirectory(Root);
            Git = new GitClient(Root);
        }

        public string Root { get; }

        public string WorktreeRoot { get; }

        public GitClient Git { get; }

        public async Task InitAsync(IReadOnlyDictionary<string, string> files)
        {
            // Copied from a template built once per test host for these files; this test writes only to its copy.
            var template = await Autopilot.TestSupport.RepoTemplates.GetAsync(files);
            Autopilot.TestSupport.RepoTemplates.CopyFolder(template, Root);
            Assert.True(Directory.Exists(Path.Combine(Root, ".git")), "the template copy has a repository");
        }

        public void Write(string relativePath, string content)
        {
            var full = Path.Combine([Root, .. relativePath.Split('/')]);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        public void Dispose()
        {
            for (var attempt = 1; attempt <= 5; attempt++)
            {
                try
                {
                    if (!Directory.Exists(_folder))
                    {
                        return;
                    }

                    foreach (var file in Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories))
                    {
                        File.SetAttributes(file, FileAttributes.Normal);
                    }

                    Directory.Delete(_folder, recursive: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(200 * attempt); // pause-allowed: retry while Windows lets go of a temporary folder
                }
            }
        }
    }

    private sealed record Setup(Repo Repo, AutopilotPipeline Pipeline, FakeTestRunner Tests, List<string> Prompts, AgentRunStore Store);

    private static PipelineDefinition TestFirst(AutopilotConfig config)
    {
        var simple = PipelineRegistry.Resolve(config);
        return simple with
        {
            Stages =
            [
                .. simple.Stages.Take(2),
                new PipelineStage("test-first", "Test first", [new PipelineStep("fix", "Fix"), new PipelineStep("green-test", "Green test")]),
                .. simple.Stages.Skip(3),
            ],
        };
    }

    /// <summary>The same stages, but the test-first stage has only the green step (the fix step is not part of it).</summary>
    private static PipelineDefinition GreenOnly(AutopilotConfig config)
    {
        var definition = TestFirst(config);
        return definition with
        {
            Stages = [.. definition.Stages.Take(2), new PipelineStage("test-first", "Test first", [new PipelineStep("green-test", "Green test")]), .. definition.Stages.Skip(3)],
        };
    }

    /// <summary>The real test-first stage: red-test, fix, green-test. Nothing saves the snapshot but the red-test step.</summary>
    private static PipelineDefinition RedFixGreen(AutopilotConfig config)
    {
        var definition = TestFirst(config);
        return definition with
        {
            Stages = [.. definition.Stages.Take(2), new PipelineStage("test-first", "Test first", [new PipelineStep("red-test", "Red test"), new PipelineStep("fix", "Fix"), new PipelineStep("green-test", "Green test")]), .. definition.Stages.Skip(3)],
        };
    }

    private const string NewRedPath = "tests/NewTests.cs";

    /// <summary>The implementer of the fix step runs <paramref name="fix"/> in the worktree and answers with <paramref name="doubts"/>. With <paramref name="writeRed"/> the pipeline runs the red-test step first and the snapshot comes from it.</summary>
    private static async Task<Setup> CreateAsync(Action<string> fix, string[]? doubts = null, FakeTestRunner? tests = null, bool saveRed = true, bool noCommands = false, bool greenOnly = false, Action<string>? writeRed = null, bool projects = false)
    {
        saveRed &= writeRed is null;
        var repo = new Repo();
        var initial = new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            ["src/Calc.cs"] = "public static class Calc { }\n",
            [RedPath] = RedText,
        };
        if (projects)
        {
            initial["src/App.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\" />\n";
            initial["tests/Calc.Tests.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\" />\n";
        }

        await repo.InitAsync(initial);
        repo.Write(".autopilot/tasks/001-add.md", "# Add numbers\nCalc.Add(a, b) should return a + b.\n");
        if (saveRed)
        {
            await RedTestSnapshot.Take(repo.Root, [RedPath]).SaveAsync(ProjectPaths.RunFolder(repo.Root, "001"), CancellationToken.None);
        }

        var prompts = new List<string>();
        var runner = new ScriptedAgent(request =>
        {
            switch (request.Role)
            {
                case AgentRole.Triage:
                    return ScriptedAgent.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "Add(2, 3) returns 5" }, risk = "low" });
                case AgentRole.RedTest:
                    writeRed?.Invoke(request.WorkingDirectory);
                    return ScriptedAgent.Answer(new { summary = "Wrote the red tests.", testsThatProveIt = new[] { "NewTests.Add" }, doubts = Array.Empty<string>() });
                case AgentRole.Implementer:
                    prompts.Add(request.Prompt);
                    fix(request.WorkingDirectory);
                    return ScriptedAgent.Answer(new { summary = "Added Calc.Add.", testsThatProveIt = new[] { "CalcTests.Add" }, doubts = doubts ?? [] });
                default:
                    return ScriptedAgent.Answer(new { verdict = "approve", findings = Array.Empty<string>() });
            }
        });

        tests ??= new FakeTestRunner();
        var workspaceFolder = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        var store = new AgentRunStore(new Autopilot.Core.Workspace.Workspace(workspaceFolder), "demo");
        var config = noCommands ? new AutopilotConfig { WritablePaths = ["src/**", "tests/**"] } : Config;
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = config,
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = new PassingFacts(),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (input, _) => new GateDecision(GateOutcome.Passed, []),
            ResolvePipeline = writeRed is not null ? RedFixGreen : greenOnly ? GreenOnly : TestFirst,
            RunSliceCommand = tests.RunAsync,
        })
        {
            AgentRunRecorder = new AgentRunRecorder(store),
        };

        await pipeline.TriageAsync("001", CancellationToken.None);
        return new Setup(repo, pipeline, tests, prompts, store);
    }

    private static void AddCalc(string worktree) =>
        File.WriteAllText(Path.Combine(worktree, "src", "Calc.cs"), "public static class Calc { public static int Add(int a, int b) => a + b; }\n");

    private static void Edit(string worktree, string relative, Func<string, string> change)
    {
        var path = Path.Combine(worktree, relative);
        File.WriteAllText(path, change(File.ReadAllText(path)));
    }

    private static void WriteNewRed(string worktree) =>
        File.WriteAllText(Path.Combine(worktree, "tests", "NewTests.cs"), RedText.Replace("CalcTests", "NewTests", StringComparison.Ordinal));

    [Fact]
    public async Task The_red_test_step_saves_the_snapshot_and_the_real_pipeline_runs_red_fix_green_to_the_gate()
    {
        var setup = await CreateAsync(AddCalc, writeRed: WriteNewRed);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        var snapshot = await RedTestSnapshot.LoadAsync(ProjectPaths.RunFolder(repo.Root, "001"), CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal([NewRedPath], snapshot.Paths);
        var prompt = Assert.Single(setup.Prompts);
        Assert.Contains(NewRedPath, prompt, StringComparison.Ordinal);
        var roles = setup.Store.ForTask("001").Select(r => r.Role).ToList();
        Assert.True(roles.IndexOf("red-test") < roles.IndexOf("fix") && roles.IndexOf("fix") < roles.IndexOf("green-test"));
    }

    [Fact]
    public async Task A_test_weakened_after_the_red_test_step_wrote_it_is_rejected_by_the_green_gate()
    {
        var setup = await CreateAsync(
            worktree =>
            {
                AddCalc(worktree);
                Edit(worktree, NewRedPath, t => t.Replace("Assert.Equal(5, Calc.Add(2, 3))", "Assert.NotNull(Calc.Add(2, 3))", StringComparison.Ordinal));
            },
            writeRed: WriteNewRed);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains(result.Decision!.Findings, f => f.RuleId == RedTestGuard.LoosenedRule);
    }

    [Fact]
    public async Task The_red_test_step_that_writes_no_test_leaves_an_empty_snapshot_and_the_fix_has_nothing_to_keep_fixed()
    {
        var setup = await CreateAsync(AddCalc, writeRed: _ => { });
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        var snapshot = await RedTestSnapshot.LoadAsync(ProjectPaths.RunFolder(repo.Root, "001"), CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(0, snapshot.Count);
        Assert.DoesNotContain("Red tests are fixed", Assert.Single(setup.Prompts), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_fix_prompt_says_the_red_tests_are_fixed_and_names_the_allowed_exception()
    {
        var setup = await CreateAsync(AddCalc);
        using var repo = setup.Repo;

        await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        var prompt = Assert.Single(setup.Prompts);
        Assert.Contains("Red tests are fixed", prompt, StringComparison.Ordinal);
        Assert.Contains(RedPath, prompt, StringComparison.Ordinal);
        Assert.Contains("Make them pass by changing production code", prompt, StringComparison.Ordinal);
        Assert.Contains("The one exception is a compile error or a wrong test setup", prompt, StringComparison.Ordinal);
        Assert.Contains("`doubts`", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unchanged_red_tests_pass_and_fix_and_green_test_are_recorded_with_result_and_time()
    {
        var setup = await CreateAsync(AddCalc);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(["fake build", "fake test"], setup.Tests.Commands);
        var runs = setup.Store.ForTask("001");
        foreach (var role in new[] { "fix", "green-test" })
        {
            var run = Assert.Single(runs, r => r.Role == role);
            Assert.True(run.Succeeded);
            Assert.NotNull(run.EndedAt);
            Assert.True(run.EndedAt >= run.StartedAt);
        }
    }

    [Fact]
    public async Task A_weakened_red_test_rejects_the_change_and_marks_green_test_failed()
    {
        var setup = await CreateAsync(worktree =>
        {
            AddCalc(worktree);
            Edit(worktree, RedPath, t => t.Replace("Assert.Equal(5, Calc.Add(2, 3))", "Assert.NotNull(Calc.Add(2, 3))", StringComparison.Ordinal));
        });
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains(RedTestGuard.LoosenedRule, result.Message, StringComparison.Ordinal);
        Assert.Contains(result.Decision!.Findings, f => f.RuleId == RedTestGuard.LoosenedRule);
        Assert.False(Assert.Single(setup.Store.ForTask("001"), r => r.Role == "green-test").Succeeded);
    }

    [Fact]
    public async Task A_deleted_red_test_rejects_the_change()
    {
        var setup = await CreateAsync(worktree =>
        {
            AddCalc(worktree);
            File.Delete(Path.Combine(worktree, RedPath));
        });
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains(RedTestGuard.DeletedRule, result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(RedPath, true)]
    [InlineData("tests/OtherTests.cs", false)]
    public async Task A_red_file_the_rebuild_dropped_is_named_in_the_finding_and_in_REJECTED_md(string dropped, bool explained)
    {
        string? projectRoot = null;
        var setup = await CreateAsync(worktree =>
        {
            AddCalc(worktree);
            File.Delete(Path.Combine(worktree, RedPath));
            // The worktree setup clears the marker, so a rebuild writes it before the steps run: do the same here.
            File.WriteAllText(Path.Combine(ProjectPaths.RunFolder(projectRoot!, "001"), AutopilotPipeline.RebuildDroppedRedFileName), dropped + "\n");
        });
        using var repo = setup.Repo;
        projectRoot = repo.Root;
        var runFolder = ProjectPaths.RunFolder(repo.Root, "001");

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        var rejected = await File.ReadAllTextAsync(Path.Combine(runFolder, "REJECTED.md"));
        Assert.Contains(RedTestGuard.DeletedRule, result.Message, StringComparison.Ordinal);
        Assert.Equal(explained, result.Message.Contains("The rebuild of the attempt dropped the red test file", StringComparison.Ordinal));
        Assert.Equal(explained, rejected.Contains("The rebuild of the attempt dropped the red test file", StringComparison.Ordinal));
        var finding = Assert.Single(result.Decision!.Findings, f => f.RuleId == RedTestGuard.DeletedRule);
        Assert.Equal(explained, finding.Message.Contains("the implementer did not remove it", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_setup_fix_reported_in_the_doubts_passes()
    {
        var setup = await CreateAsync(
            worktree =>
            {
                AddCalc(worktree);
                Edit(worktree, RedPath, t => "using System;\n" + t);
            },
            doubts: ["tests/CalcTests.cs: added a missing using (compile error)"]);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
    }

    [Fact]
    public async Task A_red_test_that_new_code_switches_off_rejects_the_change_also_when_the_doubts_name_the_file()
    {
        var setup = await CreateAsync(
            worktree =>
            {
                AddCalc(worktree);
                Edit(worktree, RedPath, t => t.Replace("Assert.Equal(5", "return;\n        Assert.Equal(5", StringComparison.Ordinal));
            },
            doubts: ["tests/CalcTests.cs: fixed the test setup"]);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains("return;", Assert.Single(result.Decision!.Findings, f => f.RuleId == RedTestGuard.LoosenedRule).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_setup_fix_not_reported_in_the_doubts_rejects_the_change()
    {
        var setup = await CreateAsync(worktree =>
        {
            AddCalc(worktree);
            Edit(worktree, RedPath, t => "using System;\n" + t);
        });
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains(RedTestGuard.UnreportedRule, result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_test_command_rejects_the_change_and_is_recorded()
    {
        var tests = new FakeTestRunner(command => command != "fake test");
        var setup = await CreateAsync(AddCalc, tests: tests);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains("greentest.failed", result.Message, StringComparison.Ordinal);
        Assert.False(Assert.Single(setup.Store.ForTask("001"), r => r.Role == "green-test").Succeeded);
    }

    [Theory]
    [InlineData("tests/CalcTests.cs: four older tests mock the replaced method, a person must rewrite them", true)]
    [InlineData("something else is unclear", false)]
    public async Task An_unchanged_fix_round_that_names_a_red_file_is_a_question_for_a_person(string doubt, bool question)
    {
        var tests = new FakeTestRunner(command => command != "fake test");
        var runs = 0;
        var setup = await CreateAsync(worktree =>
        {
            // The first run writes the fix; the fix round after the failed test command changes nothing.
            if (runs++ == 0)
            {
                AddCalc(worktree);
            }
        }, doubts: [doubt], tests: tests);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Equal(question, result.QuestionReason is not null);
        if (question)
        {
            Assert.Contains("test command failed", result.QuestionReason, StringComparison.Ordinal);
            Assert.Contains("four older tests", result.QuestionReason, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("greentest.failed", result.Message, StringComparison.Ordinal);
        }
    }

    private static bool IsTest(string command) => command.StartsWith("fake test", StringComparison.Ordinal) || command.StartsWith("dotnet test", StringComparison.Ordinal);

    // The test command runs with the harness' trx logger added; the assertions compare the command without it.
    private static List<string> Plain(IEnumerable<string> commands) =>
        [.. commands.Select(c => c.Contains(" --logger trx", StringComparison.Ordinal) ? c[..c.IndexOf(" --logger trx", StringComparison.Ordinal)] : c)];

    [Fact]
    public async Task A_flaky_test_in_an_affected_project_is_run_again_alone_and_does_not_fail_the_step()
    {
        var failedOnce = false;
        var setup = await CreateAsync(AddCalc, tests: new FakeTestRunner(command =>
        {
            if (!command.StartsWith("dotnet test", StringComparison.Ordinal) || failedOnce && !command.Contains("--filter", StringComparison.Ordinal))
            {
                return true;
            }

            var rerun = command.Contains("--filter", StringComparison.Ordinal);
            failedOnce = true;
            var folder = System.Text.RegularExpressions.Regex.Match(command, "--results-directory \"([^\"]+)\"").Groups[1].Value;
            Directory.CreateDirectory(folder);
            var failed = rerun ? 0 : 1;
            File.WriteAllText(Path.Combine(folder, "run.trx"),
                $"<TestRun><Results><UnitTestResult testName=\"Calc.Tests.Slow1\" outcome=\"{(rerun ? "Passed" : "Failed")}\" /></Results><ResultSummary><Counters total=\"20\" failed=\"{failed}\" notExecuted=\"0\" /></ResultSummary></TestRun>");
            return rerun;
        }), projects: true);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.True(ImplementOutcome.Published == result.Outcome, result.Message);
        Assert.Single(setup.Prompts);
        var rerun = Assert.Single(setup.Tests.Commands, c => c.Contains("--filter", StringComparison.Ordinal));
        Assert.StartsWith("dotnet test \"src/App.csproj\" --filter \"FullyQualifiedName~Calc.Tests.Slow1\"", rerun, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), "green-test-test-flaky.txt")));
    }

    [Fact]
    public async Task One_affected_project_is_built_and_tested_alone()
    {
        var setup = await CreateAsync(AddCalc, projects: true);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(["dotnet build \"src/App.csproj\"", "dotnet test \"src/App.csproj\""], Plain(setup.Tests.Commands));
        Assert.DoesNotContain(".slnx", string.Join(' ', setup.Tests.Commands), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Several_affected_projects_are_each_built_and_tested_and_no_project_file_is_written()
    {
        var setup = await CreateAsync(worktree =>
        {
            AddCalc(worktree);
            File.WriteAllText(Path.Combine(worktree, "tests", "Helper.cs"), "public static class Helper { }\n");
        }, projects: true);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(
            ["dotnet build \"src/App.csproj\"", "dotnet build \"tests/Calc.Tests.csproj\"", "dotnet test \"src/App.csproj\"", "dotnet test \"tests/Calc.Tests.csproj\""],
            Plain(setup.Tests.Commands));
        Assert.Equal("<Project Sdk=\"Microsoft.NET.Sdk\" />\n", File.ReadAllText(Path.Combine(repo.Root, "src", "App.csproj")));
    }

    [Fact]
    public async Task Affected_projects_are_the_nearest_project_file_up_the_folders_and_are_only_read()
    {
        using var repo = new Repo();
        await repo.InitAsync(new Dictionary<string, string>
        {
            ["a/App.csproj"] = "<Project />\n",
            ["a/deep/er/File.cs"] = "x\n",
            ["a/inner/Inner.csproj"] = "<Project />\n",
            ["a/inner/File.cs"] = "x\n",
            ["loose/File.cs"] = "x\n",
        });
        var before = Directory.EnumerateFiles(repo.Root, "*", SearchOption.AllDirectories).Where(f => !f.Contains(".git", StringComparison.Ordinal)).Order().ToList();

        var found = AffectedProjects.Find(repo.Root, ["a/deep/er/File.cs", "a/inner/File.cs", "a/deleted/Gone.cs", "loose/File.cs", "a/inner/File.cs"]);

        Assert.Equal(["a/App.csproj", "a/inner/Inner.csproj"], found);
        Assert.Equal(before, Directory.EnumerateFiles(repo.Root, "*", SearchOption.AllDirectories).Where(f => !f.Contains(".git", StringComparison.Ordinal)).Order().ToList());
    }

    [Fact]
    public async Task With_no_project_found_the_configured_full_commands_run()
    {
        var setup = await CreateAsync(AddCalc);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(["fake build", "fake test"], setup.Tests.Commands);
    }

    [Fact]
    public async Task A_green_test_that_passes_on_the_second_attempt_gives_one_more_fix_round_with_the_failure_output()
    {
        var calls = 0;
        var tests = new FakeTestRunner(command => !(IsTest(command) && Interlocked.Increment(ref calls) == 1));
        var round = 0;
        var setup = await CreateAsync(worktree =>
        {
            AddCalc(worktree);
            if (++round == 2)
            {
                File.AppendAllText(Path.Combine(worktree, "src", "Calc.cs"), "// second round\n");
            }
        }, tests: tests);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(2, setup.Prompts.Count);
        Assert.Contains("The test command failed", setup.Prompts[1], StringComparison.Ordinal);
        Assert.Contains("failed", setup.Prompts[1], StringComparison.Ordinal);
        Assert.Equal(["fake build", "fake test", "fake build", "fake test"], setup.Tests.Commands);
        var green = Assert.Single(setup.Store.ForTask("001"), r => r.Role == "green-test");
        Assert.True(green.Succeeded);
        Assert.Contains("2 attempts", green.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_failed_attempts_block_the_step_keep_the_output_and_record_the_attempts()
    {
        var tests = new FakeTestRunner(command => !IsTest(command));
        var round = 0;
        var setup = await CreateAsync(worktree =>
        {
            AddCalc(worktree);
            File.AppendAllText(Path.Combine(worktree, "src", "Calc.cs"), $"// round {++round}\n");
        }, tests: tests);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains(result.Decision!.Findings, f => f.RuleId == "greentest.failed");
        Assert.Equal(2, setup.Prompts.Count);
        Assert.Equal(["fake build", "fake test", "fake build", "fake test"], setup.Tests.Commands);
        Assert.True(File.Exists(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), "green-test-test.txt")));
        var green = Assert.Single(setup.Store.ForTask("001"), r => r.Role == "green-test");
        Assert.False(green.Succeeded);
        Assert.Contains("2 attempts", green.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_weakened_red_test_gets_no_extra_attempt_even_when_the_tests_fail()
    {
        var tests = new FakeTestRunner(command => !IsTest(command));
        var setup = await CreateAsync(worktree =>
        {
            AddCalc(worktree);
            Edit(worktree, RedPath, t => t.Replace("Assert.Equal(5, Calc.Add(2, 3))", "Assert.NotNull(Calc.Add(2, 3))", StringComparison.Ordinal));
        }, tests: tests);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains(result.Decision!.Findings, f => f.RuleId == RedTestGuard.LoosenedRule);
        Assert.Single(setup.Prompts);
        Assert.Equal(["fake build", "fake test"], setup.Tests.Commands);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_a_saved_red_snapshot_the_fix_step_fails_clearly_and_runs_nothing(bool noCommands)
    {
        var setup = await CreateAsync(AddCalc, saveRed: false, noCommands: noCommands);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Failed, result.Outcome);
        Assert.Contains("no snapshot of the red tests", result.Message, StringComparison.Ordinal);
        Assert.Empty(setup.Prompts);
        Assert.Empty(setup.Tests.Commands);
        Assert.DoesNotContain(setup.Store.ForTask("001"), r => r.Role == "green-test" && r.Succeeded == true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_green_step_alone_without_a_snapshot_fails_clearly_even_when_no_commands_are_set(bool noCommands)
    {
        var setup = await CreateAsync(AddCalc, saveRed: false, noCommands: noCommands, greenOnly: true);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Failed, result.Outcome);
        Assert.Contains("green-test step cannot run", result.Message, StringComparison.Ordinal);
        Assert.Empty(setup.Tests.Commands);
        var green = Assert.Single(setup.Store.ForTask("001"), r => r.Role == "green-test");
        Assert.False(green.Succeeded);
    }
}
