using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Process;
using Autopilot.Core.Runs;

namespace Autopilot.Cli.Tests;

/// <summary>commands.setup runs in the implementer's worktree before the first agent turn (task 692). No real process starts here.</summary>
[Trait("Category", "E2E")]
public sealed class PipelineWorktreeSetupTests
{
    private sealed class Facts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "fake log"), evidence));
    }

    private sealed record SetupCall(string Command, string WorkingDirectory, TimeSpan Timeout);

    private sealed record Outcome(ImplementResult Result, List<SetupCall> Calls, List<string> Order, string Log, int ImplementerRuns, IReadOnlyList<AgentRunRecord> Steps, List<int> Builds);

    private static ProcessResult Done(int exit, bool timedOut = false) =>
        new(exit, "out", exit == 0 ? string.Empty : "boom", "out", timedOut, TimeSpan.Zero);

    private static async Task<TestRepo> ProjectAsync(params string[] ids)
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            ["src/Calc.cs"] = "public static class Calc { }\n",
        });
        foreach (var id in ids)
        {
            repo.Write($".autopilot/tasks/{id}-add.md", "# Add numbers\nCalc.Add(a, b) should return a + b.\n");
        }

        return repo;
    }

    private static Task<Outcome> RunAsync(TestRepo repo, string? setup, Func<ProcessResult> fake, params string[] ids) =>
        RunAsync(repo, setup, fake, new SliceCommandResult(true, "Build succeeded."), "dotnet build", ids);

    private static async Task<Outcome> RunAsync(TestRepo repo, string? setup, Func<ProcessResult> fake, SliceCommandResult build, string? buildCommand, params string[] ids)
    {
        var calls = new List<SetupCall>();
        var order = new List<string>();
        var runs = 0;
        var builds = new List<int>(); // the number of implementer runs so far at each build command call
        var runner = new FakeAgentRunner((request, _) =>
        {
            switch (request.Role)
            {
                case AgentRole.Triage:
                    return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Small.", acceptanceCriteria = new[] { "Add(2, 3) returns 5" }, risk = "low" });
                case AgentRole.Implementer:
                    runs++;
                    order.Add("agent");
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", "Calc.cs"), "public static class Calc { public static int Add(int a, int b) => a + b; }\n");
                    return FakeAgentRunner.Answer(new { summary = "Done.", testsThatProveIt = new[] { "CalcTests.Add" }, doubts = Array.Empty<string>() });
                default:
                    return FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() });
            }
        });
        var log = new StringWriter();
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = new AutopilotConfig
            {
                BaseBranch = "main",
                Commands = new CommandsConfig { Build = buildCommand!, Test = "dotnet test", Setup = setup },
                WritablePaths = ["src/**", "tests/**"],
            },
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = new Facts(),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
            Log = log,
            RunWorktreeBuild = (command, _, _) =>
            {
                builds.Add(runs);
                return Task.FromResult(build);
            },
            RunSetup = (command, dir, timeout, _) =>
            {
                calls.Add(new SetupCall(command, dir, timeout));
                order.Add("setup");
                return Task.FromResult(fake());
            },
        });
        var workspaceFolder = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        try
        {
            var store = new AgentRunStore(new Autopilot.Core.Workspace.Workspace(workspaceFolder), "demo");
            pipeline.AgentRunRecorder = new AgentRunRecorder(store);
            ImplementResult result = null!;
            var steps = new List<AgentRunRecord>();
            foreach (var id in ids)
            {
                Assert.True(Assert.Single(await pipeline.TriageAsync(id, CancellationToken.None)).Succeeded);
                result = await pipeline.ImplementAsync(id, CancellationToken.None);
                steps.AddRange(store.ForTask(id).Where(r => r.Role == AgentRunRoles.Setup));
            }

            return new Outcome(result, calls, order, log.ToString(), runs, steps, builds);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(workspaceFolder, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Setup_runs_in_the_worktree_before_the_first_agent_turn_with_the_timeout()
    {
        using var repo = await ProjectAsync("001");
        var cwd = Directory.GetCurrentDirectory();

        var outcome = await RunAsync(repo, "npm ci", () => Done(0), "001");

        Assert.Equal(ImplementOutcome.Published, outcome.Result.Outcome);
        Assert.Equal(["setup", "agent"], outcome.Order);
        var call = Assert.Single(outcome.Calls);
        Assert.Equal("npm ci", call.Command);
        Assert.StartsWith(Path.GetFullPath(repo.WorktreeRoot), Path.GetFullPath(call.WorkingDirectory));
        Assert.NotEqual(Path.GetFullPath(repo.Root), Path.GetFullPath(call.WorkingDirectory));
        Assert.Equal(AutopilotPipeline.SetupTimeout, call.Timeout);
        Assert.Equal(cwd, Directory.GetCurrentDirectory());
        Assert.Contains("setup", outcome.Log, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), AutopilotPipeline.SetupOutputFileName)));
        var step = Assert.Single(outcome.Steps);
        Assert.True(step.Succeeded);
        Assert.False(step.Skipped);
        Assert.NotNull(step.EndedAt);
    }

    [Fact]
    public async Task Setup_is_skipped_on_a_cache_hit()
    {
        using var repo = await ProjectAsync("001", "002");

        var outcome = await RunAsync(repo, "npm ci", () => Done(0), "001", "002");

        Assert.Equal(ImplementOutcome.Published, outcome.Result.Outcome);
        Assert.Single(outcome.Calls);
        Assert.Equal(["setup", "agent", "agent"], outcome.Order);
        Assert.Contains("skipped", outcome.Log, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, outcome.Steps.Count);
        Assert.False(outcome.Steps[0].Skipped);
        Assert.True(outcome.Steps[1].Skipped);
        Assert.Contains("cache hit", outcome.Steps[1].Error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Nothing_runs_when_setup_is_missing_empty_or_blank(string? setup)
    {
        using var repo = await ProjectAsync("001");

        var outcome = await RunAsync(repo, setup, () => Done(0), "001");

        Assert.Equal(ImplementOutcome.Published, outcome.Result.Outcome);
        Assert.Empty(outcome.Calls);
        Assert.Empty(outcome.Steps);
        Assert.Equal(["agent"], outcome.Order);
        Assert.False(File.Exists(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), AutopilotPipeline.SetupOutputFileName)));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(-1, true)]
    public async Task A_failed_or_timed_out_setup_is_an_infrastructure_failure_and_no_agent_runs(int exit, bool timedOut)
    {
        using var repo = await ProjectAsync("001");

        var outcome = await RunAsync(repo, "npm ci", () => Done(exit, timedOut), "001");

        Assert.Equal(ImplementOutcome.Failed, outcome.Result.Outcome);
        Assert.Equal(0, outcome.ImplementerRuns);
        Assert.Equal(["setup"], outcome.Order);
        Assert.NotNull(InfrastructureErrors.Classify(outcome.Result.Message));
        Assert.True(File.Exists(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), AutopilotPipeline.SetupOutputFileName)));
        var step = Assert.Single(outcome.Steps);
        Assert.False(step.Succeeded);
        Assert.Contains(AutopilotPipeline.SetupOutputFileName, step.Error);
    }

    [Fact]
    public async Task A_setup_runner_that_throws_is_an_infrastructure_failure_not_an_exception()
    {
        using var repo = await ProjectAsync("001");

        var outcome = await RunAsync(repo, "npm ci", () => throw new InvalidOperationException("no shell"), "001");

        Assert.Equal(ImplementOutcome.Failed, outcome.Result.Outcome);
        Assert.Equal(0, outcome.ImplementerRuns);
        Assert.NotNull(InfrastructureErrors.Classify(outcome.Result.Message));
    }

    [Fact]
    public async Task A_project_load_error_in_the_first_build_stops_the_run_before_the_agent_and_keeps_the_log()
    {
        using var repo = await ProjectAsync("001");

        var outcome = await RunAsync(repo, null, () => Done(0), new SliceCommandResult(false, "error MSB4025: The project file could not be loaded."), "dotnet build", "001");

        Assert.Equal(ImplementOutcome.Failed, outcome.Result.Outcome);
        Assert.Equal(0, outcome.ImplementerRuns);
        Assert.Equal([0], outcome.Builds);
        Assert.StartsWith(InfrastructureErrors.SetupFailedMarker, outcome.Result.Message, StringComparison.Ordinal);
        Assert.Contains("MSB4025", File.ReadAllText(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), AutopilotPipeline.WorktreeBuildOutputFileName)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "error CS0246: The type or namespace name 'X' could not be found")]
    [InlineData(true, "Build succeeded.")]
    public async Task Another_red_build_or_a_green_one_goes_on_to_the_agent(bool succeeded, string output)
    {
        using var repo = await ProjectAsync("001");

        var outcome = await RunAsync(repo, null, () => Done(0), new SliceCommandResult(succeeded, output), "dotnet build", "001");

        Assert.Equal(1, outcome.ImplementerRuns);
        Assert.Equal(0, outcome.Builds[0]); // the first build ran before the agent
        Assert.False(File.Exists(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), AutopilotPipeline.WorktreeBuildOutputFileName)));
    }

    [Fact]
    public async Task No_build_runs_before_the_agent_without_a_build_command()
    {
        using var repo = await ProjectAsync("001");

        var outcome = await RunAsync(repo, null, () => Done(0), new SliceCommandResult(false, "error MSB4025"), null, "001");

        Assert.Equal(1, outcome.ImplementerRuns);
        Assert.Empty(outcome.Builds);
    }

    [Theory]
    [InlineData("error MSB4025: The project file could not be loaded.", "MSB4025")]
    [InlineData("error MSB4019: The imported project was not found.", "MSB4019")]
    [InlineData("error NETSDK1004: Assets file 'obj/project.assets.json' not found.", "NETSDK1004")]
    [InlineData("error CS0246: The type or namespace name could not be found", null)]
    [InlineData("", null)]
    public void Project_load_errors_are_found_by_code(string output, string? expected) =>
        Assert.Equal(expected, ProjectLoadErrors.Find(output));

    [Fact]
    public void The_gate_setup_failure_message_is_not_an_infrastructure_error()
    {
        Assert.Null(InfrastructureErrors.Classify(SetupStep.FailureMessage("npm ci")));
    }
}
