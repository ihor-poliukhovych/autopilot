using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using static Autopilot.Core.Tests.Pipeline.GreenTestStepTests;

namespace Autopilot.Core.Tests.Pipeline;

/// <summary>Test first, step 2: the harness checks that the new tests are really red, over a fake test runner.</summary>
public sealed class RedCheckTests
{
    private const string AssertionOutput = """
          Failed NewTests.Add [4 ms]
          Error Message:
           Assert.Equal() Failure: Expected 5, Actual 0
        Failed!  - Failed: 1, Passed: 3, Skipped: 0, Total: 4
        """;

    private const string MissingBehaviourOutput = """
          Failed NewTests.Subtract [2 ms]
          Error Message:
           System.NotImplementedException : The method or operation is not implemented.
        Failed!  - Failed: 1, Passed: 0, Skipped: 0, Total: 1
        """;

    private const string CompileOutput = "NewTests.cs(9,24): error CS1061: 'Calc' does not contain a definition for 'Add' [Tests.csproj]\nBuild FAILED.";

    private const string CrashOutput = "The active test run was aborted. Reason: Test host process crashed : Stack overflow.\nTest Run Aborted.";

    private const string PassOutput = "Passed!  - Failed: 0, Passed: 4, Skipped: 0, Total: 4";

    private const string NoTestsOutput = "No test is available in Tests.dll. Make sure that test discoverers are registered.\nTotal tests: 0";

    private static SliceCommandResult Ok(string output = "built") => new(true, output);

    private static SliceCommandResult Fail(string output) => new(false, output);

    // The classifier

    [Fact]
    public void A_failing_assertion_is_red_and_names_the_failing_test()
    {
        var result = RedCheck.Evaluate(Ok(), Fail(AssertionOutput));

        Assert.Equal(RedKind.RedProven, result.Kind);
        Assert.True(result.Proven);
        Assert.Equal("red-proven", result.Outcome);
        Assert.Equal(["NewTests.Add"], result.FailingTests);
    }

    [Fact]
    public void A_missing_behaviour_at_run_time_is_red()
    {
        var result = RedCheck.Evaluate(Ok(), Fail(MissingBehaviourOutput));

        Assert.Equal(RedKind.RedProven, result.Kind);
        Assert.Equal(["NewTests.Subtract"], result.FailingTests);
    }

    [Fact]
    public void A_compile_error_in_the_test_run_is_not_red()
    {
        var result = RedCheck.Evaluate(Ok(), Fail(CompileOutput));

        Assert.Equal(RedKind.CompileError, result.Kind);
        Assert.False(result.Proven);
        Assert.Equal("compile-error", result.Outcome);
        Assert.Empty(result.FailingTests);
    }

    [Fact]
    public void A_crash_of_the_test_host_is_not_red_even_when_a_test_failed_before_it()
    {
        var result = RedCheck.Evaluate(Ok(), Fail("  Failed NewTests.Add [4 ms]\n" + CrashOutput));

        Assert.Equal(RedKind.HostCrash, result.Kind);
        Assert.False(result.Proven);
        Assert.Equal("host-crash", result.Outcome);
    }

    [Fact]
    public void A_failed_run_that_names_no_failing_test_is_not_red()
    {
        var result = RedCheck.Evaluate(Ok(), Fail("something went wrong"));

        Assert.Equal(RedKind.HostCrash, result.Kind);
    }

    [Theory]
    [InlineData(PassOutput, 0)]
    public void Tests_that_all_pass_are_not_proven_red(string output, int failing)
    {
        var result = RedCheck.Evaluate(Ok(), Ok(output));

        Assert.Equal(RedKind.RedNotProven, result.Kind);
        Assert.Equal("red-not-proven", result.Outcome);
        Assert.Equal(failing, result.FailingTests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_run_that_finds_no_tests_is_not_red(bool succeeded)
    {
        var result = RedCheck.Evaluate(Ok(), new SliceCommandResult(succeeded, NoTestsOutput));

        Assert.Equal(RedKind.NoTests, result.Kind);
        Assert.False(result.Proven);
        Assert.Equal("no-tests", result.Outcome);
    }

    [Fact]
    public async Task A_failed_build_is_a_build_error_and_the_tests_do_not_run()
    {
        var runner = new FakeRunner(build: Fail("MSBuild failed"), tests: [Fail(AssertionOutput)]);

        var result = await RedCheck.RunAsync(runner, "wt", CancellationToken.None);

        Assert.Equal(RedKind.BuildError, result.Kind);
        Assert.Equal("build-error", result.Outcome);
        Assert.Equal(0, runner.TestRuns);
    }

    [Theory]
    [InlineData("FAILED tests/test_calc.py::test_add - assert 0 == 5\n=== 1 failed, 2 passed ===", "tests/test_calc.py::test_add")]
    [InlineData("  ✕ adds two numbers (3 ms)\nTests: 1 failed, 2 passed, 3 total", "adds two numbers")]
    [InlineData("--- FAIL: TestAdd (0.00s)\nFAIL", "TestAdd")]
    [InlineData("test calc::tests::add ... FAILED\ntest result: FAILED. 0 passed; 1 failed", "calc::tests::add")]
    public void Failing_test_names_are_read_from_other_runners_too(string output, string name)
    {
        var result = RedCheck.Evaluate(Ok(), Fail(output));

        Assert.Equal(RedKind.RedProven, result.Kind);
        Assert.Equal([name], result.FailingTests);
    }

    [Theory]
    [InlineData("ERROR collecting tests/test_calc.py\nImportError: cannot import name 'add'")]
    [InlineData("Test suite failed to run\nerror TS2339: Property 'add' does not exist")]
    public void A_load_or_collection_error_is_not_red(string output) =>
        Assert.Equal(RedKind.CompileError, RedCheck.Evaluate(Ok(), Fail(output)).Kind);

    // The step in a pipeline run

    private sealed class FakeRunner(SliceCommandResult? build = null, IReadOnlyList<SliceCommandResult>? tests = null) : ITestRunner
    {
        private readonly Queue<SliceCommandResult> _tests = new(tests ?? [Ok(PassOutput)]);
        private SliceCommandResult _last = Ok(PassOutput);

        public int TestRuns { get; private set; }

        public int BuildRuns { get; private set; }

        public Task<SliceCommandResult?> BuildAsync(string worktree, CancellationToken ct)
        {
            BuildRuns++;
            return Task.FromResult<SliceCommandResult?>(build ?? Ok());
        }

        public Task<SliceCommandResult?> TestAsync(string worktree, CancellationToken ct)
        {
            TestRuns++;
            _last = _tests.Count > 0 ? _tests.Dequeue() : _last;
            return Task.FromResult<SliceCommandResult?>(_last);
        }
    }

    private sealed record Setup(Repo Repo, AutopilotPipeline Pipeline, FakeRunner Tests, List<string> RedPrompts, AgentRunStore Store);

    private static async Task<Setup> CreateAsync(FakeRunner tests, bool writeTests = true)
    {
        var repo = new Repo();
        await repo.InitAsync(new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            ["src/Calc.cs"] = "public static class Calc { }\n",
        });
        repo.Write(".autopilot/tasks/001-add.md", "# Add numbers\nCalc.Add(a, b) should return a + b.\n");

        var redPrompts = new List<string>();
        var runner = new ScriptedAgent(request =>
        {
            switch (request.Role)
            {
                case AgentRole.Triage:
                    return ScriptedAgent.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "Add(2, 3) returns 5" }, risk = "low" });
                case AgentRole.RedTest:
                    redPrompts.Add(request.Prompt);
                    if (writeTests)
                    {
                        Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "tests"));
                        File.WriteAllText(Path.Combine(request.WorkingDirectory, "tests", "NewTests.cs"), $"// version {redPrompts.Count}\n[Fact]\npublic void Add() {{ Assert.Equal(5, Calc.Add(2, 3)); }}\n");
                    }

                    return ScriptedAgent.Answer(new { summary = "Wrote tests.", testsThatProveIt = new[] { "NewTests.Add" }, doubts = Array.Empty<string>() });
                case AgentRole.Implementer:
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", "Calc.cs"), "public static class Calc { public static int Add(int a, int b) => a + b; }\n");
                    return ScriptedAgent.Answer(new { summary = "Added Calc.Add.", testsThatProveIt = new[] { "NewTests.Add" }, doubts = Array.Empty<string>() });
                default:
                    return ScriptedAgent.Answer(new { verdict = "approve", findings = Array.Empty<string>() });
            }
        });

        var config = new AutopilotConfig
        {
            Commands = new CommandsConfig { Build = "fake build", Test = "fake test" },
            WritablePaths = ["src/**", "tests/**"],
        };
        var store = new AgentRunStore(new Autopilot.Core.Workspace.Workspace(Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12])), "demo");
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
            EvaluateGate = (_, _) => new Autopilot.Core.Gate.GateDecision(Autopilot.Core.Gate.GateOutcome.Passed, []),
            ResolvePipeline = c =>
            {
                var simple = PipelineRegistry.Resolve(c);
                return simple with
                {
                    Stages =
                    [
                        .. simple.Stages.Take(2),
                        new PipelineStage("test-first", "Test first", [new PipelineStep("red-test", "Red test"), new PipelineStep("fix", "Fix")]),
                        .. simple.Stages.Skip(3),
                    ],
                };
            },
            TestRunner = tests,
        })
        {
            AgentRunRecorder = new AgentRunRecorder(store),
        };

        await pipeline.TriageAsync("001", CancellationToken.None);
        return new Setup(repo, pipeline, tests, redPrompts, store);
    }

    [Fact]
    public async Task A_failing_new_test_proves_red_and_its_name_is_stored_on_the_red_test_step()
    {
        var setup = await CreateAsync(new FakeRunner(tests: [Fail(AssertionOutput)]));
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        var step = Assert.Single(setup.Store.ForTask("001"), r => r.Role == "red-test");
        Assert.Equal("red-proven", step.Outcome);
        Assert.Equal("NewTests.Add", step.Details);
        Assert.Single(setup.RedPrompts);
        Assert.Equal(1, setup.Tests.BuildRuns);
        Assert.Equal(1, setup.Tests.TestRuns);
    }

    [Fact]
    public async Task All_tests_passing_asks_the_agent_exactly_once_then_continues_with_a_warning()
    {
        var setup = await CreateAsync(new FakeRunner(tests: [Ok(PassOutput), Ok(PassOutput)]));
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(2, setup.RedPrompts.Count);
        Assert.DoesNotContain("Your tests all passed", setup.RedPrompts[0], StringComparison.Ordinal);
        Assert.Contains("Your tests all passed", setup.RedPrompts[1], StringComparison.Ordinal);
        Assert.Equal(2, setup.Tests.TestRuns);
        var step = setup.Store.ForTask("001").Last(r => r.Role == "red-test");
        Assert.Equal("red-not-proven", step.Outcome);
        Assert.Contains("asked once more", step.Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_retry_that_writes_a_real_failing_test_proves_red()
    {
        var setup = await CreateAsync(new FakeRunner(tests: [Ok(PassOutput), Fail(AssertionOutput)]));
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(2, setup.RedPrompts.Count);
        Assert.Equal(2, setup.Tests.TestRuns);
        var step = setup.Store.ForTask("001").Last(r => r.Role == "red-test");
        Assert.Equal("red-proven", step.Outcome);
        Assert.Equal("NewTests.Add", step.Details);
    }

    [Theory]
    [InlineData(CompileOutput, "compile-error")]
    [InlineData(CrashOutput, "host-crash")]
    [InlineData(NoTestsOutput, "no-tests")]
    public async Task A_compile_error_a_crash_or_no_tests_is_recorded_without_a_retry(string output, string outcome)
    {
        var setup = await CreateAsync(new FakeRunner(tests: [Fail(output)]));
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Single(setup.RedPrompts);
        Assert.Equal(1, setup.Tests.TestRuns);
        Assert.Equal(outcome, Assert.Single(setup.Store.ForTask("001"), r => r.Role == "red-test").Outcome);
    }

    [Fact]
    public async Task A_failed_build_is_recorded_as_a_build_error_and_the_tests_are_not_run()
    {
        var setup = await CreateAsync(new FakeRunner(build: Fail("build broke"), tests: [Fail(AssertionOutput)]));
        using var repo = setup.Repo;

        await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        var step = Assert.Single(setup.Store.ForTask("001"), r => r.Role == "red-test");
        Assert.Equal("build-error", step.Outcome);
        Assert.Contains("build broke", step.Details, StringComparison.Ordinal);
        Assert.Equal(0, setup.Tests.TestRuns);
        Assert.Single(setup.RedPrompts);
    }

    [Fact]
    public async Task A_step_that_wrote_no_test_file_records_no_tests_and_runs_nothing()
    {
        var setup = await CreateAsync(new FakeRunner(), writeTests: false);
        using var repo = setup.Repo;

        await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal("no-tests", Assert.Single(setup.Store.ForTask("001"), r => r.Role == "red-test").Outcome);
        Assert.Equal(0, setup.Tests.BuildRuns);
        Assert.Equal(0, setup.Tests.TestRuns);
    }
}
