using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;

namespace Autopilot.Cli.Tests;

/// <summary>commands.setup runs in the implementer's worktree before the first agent turn (task 692).</summary>
public sealed class PipelineWorktreeSetupTests
{
    private sealed class Facts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "fake log"), evidence));
    }

    private static async Task<TestRepo> ProjectAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            ["src/Calc.cs"] = "public static class Calc { }\n",
        });
        repo.Write(".autopilot/tasks/001-add.md", "# Add numbers\nCalc.Add(a, b) should return a + b.\n");
        return repo;
    }

    private sealed record Outcome(ImplementResult Result, List<bool> SetupDoneAtTurn, string Log, int ImplementerRuns);

    private static async Task<Outcome> RunAsync(TestRepo repo, string? setup)
    {
        var seen = new List<bool>();
        var runs = 0;
        var runner = new FakeAgentRunner((request, _) =>
        {
            switch (request.Role)
            {
                case AgentRole.Triage:
                    return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Small.", acceptanceCriteria = new[] { "Add(2, 3) returns 5" }, risk = "low" });
                case AgentRole.Implementer:
                    runs++;
                    seen.Add(Directory.Exists(Path.Combine(request.WorkingDirectory, "node_modules")));
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", "Calc.cs"), "public static class Calc { public static int Add(int a, int b) => a + b; }\n");
                    if (Directory.Exists(Path.Combine(request.WorkingDirectory, "node_modules")))
                    {
                        File.WriteAllText(Path.Combine(request.WorkingDirectory, "node_modules", "dep.js"), "x");
                    }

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
                Commands = new CommandsConfig { Build = "dotnet build", Test = "dotnet test", Setup = setup },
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
        });
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);
        var result = await pipeline.ImplementAsync("001", CancellationToken.None);
        return new Outcome(result, seen, log.ToString(), runs);
    }

    [Fact]
    public async Task Setup_runs_in_the_worktree_before_the_first_agent_turn_and_install_folders_are_not_committed()
    {
        using var repo = await ProjectAsync();

        var outcome = await RunAsync(repo, "mkdir node_modules");

        Assert.Equal(ImplementOutcome.Published, outcome.Result.Outcome);
        Assert.Equal([true], outcome.SetupDoneAtTurn);
        Assert.Contains("setup", outcome.Log, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), AutopilotPipeline.SetupOutputFileName)));
        var files = await repo.GitAsync("ls-tree", "-r", "--name-only", "autopilot/001");
        Assert.DoesNotContain("node_modules", files);
        Assert.Contains("src/Calc.cs", files);
    }

    [Fact]
    public async Task Nothing_runs_when_setup_is_not_configured()
    {
        using var repo = await ProjectAsync();

        var outcome = await RunAsync(repo, null);

        Assert.Equal(ImplementOutcome.Published, outcome.Result.Outcome);
        Assert.Equal([false], outcome.SetupDoneAtTurn);
        Assert.False(File.Exists(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), AutopilotPipeline.SetupOutputFileName)));
    }

    [Fact]
    public async Task A_failed_setup_is_an_infrastructure_failure_and_no_agent_runs()
    {
        using var repo = await ProjectAsync();

        var outcome = await RunAsync(repo, "exit 1");

        Assert.Equal(ImplementOutcome.Failed, outcome.Result.Outcome);
        Assert.Equal(0, outcome.ImplementerRuns);
        Assert.NotNull(InfrastructureErrors.Classify(outcome.Result.Message));
        Assert.False(await repo.Git.BranchExistsAsync("autopilot/001"));
    }

    [Fact]
    public void The_gate_setup_failure_message_is_not_an_infrastructure_error()
    {
        Assert.Null(InfrastructureErrors.Classify(SetupStep.FailureMessage("npm ci")));
    }
}
