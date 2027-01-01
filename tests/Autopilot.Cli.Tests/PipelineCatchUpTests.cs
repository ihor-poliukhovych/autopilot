using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;

namespace Autopilot.Cli.Tests;

/// <summary>
/// The base branch moves while the agents work (in a pool, other tasks merge into the integration branch). Before the
/// gate the task branch takes in the new head, so the gate checks the files that will be merged.
/// </summary>
[Trait("Category", "E2E")]
public sealed class PipelineCatchUpTests
{
    private const string Original = "public static class Calc { }\n";

    private sealed class Facts : IGateFactsCollector
    {
        public string? Base { get; private set; }

        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct)
        {
            Base = baseCommit;
            return Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "fake log"), evidence));
        }
    }

    private static AutopilotConfig Config() => new()
    {
        BaseBranch = "main",
        Commands = new CommandsConfig { Build = "dotnet build", Test = "dotnet test" },
        WritablePaths = ["src/**", "tests/**"],
    };

    private static async Task<TestRepo> ProjectAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            ["src/Calc.cs"] = Original,
        });
        repo.Write(".autopilot/tasks/001-add.md", "# Add numbers\nCalc.Add(a, b) should return a + b.\n");
        return repo;
    }

    // Another task lands on main while this one is being implemented.
    private static void LandOnMain(TestRepo repo, string file, string text)
    {
        repo.Write(file, text);
        repo.GitAsync("add", "-A").GetAwaiter().GetResult();
        repo.GitAsync("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "other task").GetAwaiter().GetResult();
    }

    // What the System diff compares the task branch with.
    private static string BaseFile(TestRepo repo) =>
        File.ReadAllText(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), AutopilotPipeline.BaseFileName));

    private static async Task<(ImplementResult Result, Facts Facts, List<string> Prompts, string Log)> RunAsync(
        TestRepo repo, string otherFile, string otherText, Func<string, string>? resolve = null)
    {
        var prompts = new List<string>();
        var facts = new Facts();
        var runner = new FakeAgentRunner((request, _) =>
        {
            switch (request.Role)
            {
                case AgentRole.Triage:
                    return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Small.", acceptanceCriteria = new[] { "Add(2, 3) returns 5" }, risk = "low" });
                case AgentRole.Implementer:
                    prompts.Add(request.Prompt);
                    var calc = Path.Combine(request.WorkingDirectory, "src", "Calc.cs");
                    if (prompts.Count == 1)
                    {
                        File.WriteAllText(calc, "public static class Calc { public static int Add(int a, int b) => a + b; }\n");
                        LandOnMain(repo, otherFile, otherText);
                    }
                    else if (resolve is not null)
                    {
                        File.WriteAllText(calc, resolve(File.ReadAllText(calc)));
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
            Config = Config(),
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = facts,
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
            Log = log,
        });
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);
        var result = await pipeline.ImplementAsync("001", CancellationToken.None);
        return (result, facts, prompts, log.ToString());
    }

    [Fact]
    public async Task A_base_that_moved_is_merged_in_before_the_gate_and_the_gate_compares_with_the_new_head()
    {
        using var repo = await ProjectAsync();

        var (result, facts, prompts, _) = await RunAsync(repo, "src/Other.cs", "class Other {}\n");

        var head = await repo.Git.GetCommitAsync("main");
        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(head, facts.Base);
        Assert.True(await repo.Git.IsAncestorAsync(head, "autopilot/001"));
        Assert.Single(prompts);
        Assert.Equal($"main {head}", BaseFile(repo));
    }

    [Fact]
    public async Task A_task_started_after_the_pool_switched_branches_is_cut_from_the_new_branch()
    {
        using var repo = await ProjectAsync();
        await repo.GitAsync("checkout", "-q", "-b", "integration/new", "main");
        repo.Write("src/Carried.cs", "class Carried {}\n");
        await repo.Git.CommitAllAsync(repo.Root, "carried");
        await repo.GitAsync("checkout", "-q", "main");
        repo.Write(".autopilot/tasks/001-add.md", "# Add numbers\nCalc.Add(a, b) should return a + b.\n"); // the commit above took the file to the branch
        var facts = new Facts();
        var runner = new FakeAgentRunner((request, _) => request.Role switch
        {
            AgentRole.Triage => FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Small.", acceptanceCriteria = new[] { "Add(2, 3) returns 5" }, risk = "low" }),
            AgentRole.Implementer => WriteCalc(request.WorkingDirectory),
            _ => FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() }),
        });
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = Config(),
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = facts,
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
            Log = new StringWriter(),
        })
        {
            BaseBranchNow = () => "integration/new",
        };
        var triaged = Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None));
        Assert.True(triaged.Succeeded, triaged.ToString());

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        var newHead = await repo.Git.GetCommitAsync("integration/new");
        Assert.Equal(newHead, facts.Base);
        Assert.True(await repo.Git.IsAncestorAsync(newHead, "autopilot/001"));
    }

    private static AgentRunResult WriteCalc(string folder)
    {
        File.WriteAllText(Path.Combine(folder, "src", "Calc.cs"), "public static class Calc { public static int Add(int a, int b) => a + b; }\n");
        return FakeAgentRunner.Answer(new { summary = "Done.", testsThatProveIt = new[] { "CalcTests.Add" }, doubts = Array.Empty<string>() });
    }

    [Fact]
    public async Task A_conflict_with_the_moved_base_is_resolved_by_the_implementer_in_place()
    {
        using var repo = await ProjectAsync();

        var (result, facts, prompts, _) = await RunAsync(repo, "src/Calc.cs", "public static class Calc { public static int Sub(int a, int b) => a - b; }\n",
            _ => "public static class Calc { public static int Add(int a, int b) => a + b; public static int Sub(int a, int b) => a - b; }\n");

        var head = await repo.Git.GetCommitAsync("main");
        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(2, prompts.Count);
        Assert.Contains("## Files with conflicts", prompts[1], StringComparison.Ordinal);
        Assert.Contains("`src/Calc.cs`", prompts[1], StringComparison.Ordinal);
        Assert.Equal(head, facts.Base);
        Assert.True(await repo.Git.IsAncestorAsync(head, "autopilot/001"));
    }

    [Fact]
    public async Task A_conflict_that_is_not_resolved_undoes_the_merge_and_keeps_the_old_base()
    {
        using var repo = await ProjectAsync();
        var start = await repo.Git.GetCommitAsync("main");

        var (result, facts, prompts, log) = await RunAsync(repo, "src/Calc.cs", "public static class Calc { public static int Sub(int a, int b) => a - b; }\n",
            text => text); // leaves the conflict markers

        var head = await repo.Git.GetCommitAsync("main");
        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(2, prompts.Count);
        Assert.Equal(start, facts.Base);
        Assert.Equal($"main {start}", BaseFile(repo));
        Assert.False(await repo.Git.IsAncestorAsync(head, "autopilot/001"));
        Assert.Contains("the merge was undone", log, StringComparison.Ordinal);
    }
}
