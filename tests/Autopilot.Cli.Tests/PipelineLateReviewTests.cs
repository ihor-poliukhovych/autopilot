using Autopilot.Core.Git;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;

namespace Autopilot.Cli.Tests;

/// <summary>What an agent changes after the review step is read before the change is published (ADR 0339).</summary>
[Trait("Category", "E2E")]
public sealed class PipelineLateReviewTests
{
    private const string SecondModel = "second-model";

    private sealed class World
    {
        public List<string> Events { get; } = [];
        public List<string> ReviewerPrompts { get; } = [];
        public List<Evidence> Gates { get; } = [];
        public List<string> GateHeads { get; } = [];

        /// <summary>The first gate says the tests failed.</summary>
        public bool FirstGateFails { get; set; } = true;

        /// <summary>The reviewer's answer of each run, by its number.</summary>
        public Func<int, object> Review { get; set; } = run => Approve(run == 1 ? "low" : "high");

        /// <summary>Runs while the first implementer works: another task lands on the base branch.</summary>
        public Action<string>? DuringImplementer { get; set; }

        public Func<string, string>? Resolve { get; set; }
        /// <summary>What git says is not committed in the task's worktree when the gate starts.</summary>
        public string? LeftInWorktree { get; set; }
        public string? Worktree { get; set; }
        public string? BaseOfGate { get; set; }

        /// <summary>Whether the files an unresolved conflict left are there when the gate starts: src/Stray.cs, src/Hidden.cs, tests/Stray.cs, node_modules/x/index.js.</summary>
        public bool[] StrayHiddenInstalled { get; set; } = [];
        public int ImplementerRuns { get; set; }
        public int ReviewerRuns { get; set; }
    }

    private static object Approve(string risk, string[]? notes = null) => new
    {
        verdict = "approve",
        findings = Array.Empty<string>(),
        notes = notes ?? [],
        shippingRisk = new { level = risk, reason = "because" },
    };

    private static object AskForChanges() => new { verdict = "request-changes", findings = new[] { PipelineTests.NegativeCaseFinding } };

    private sealed class Facts(World world) : IGateFactsCollector
    {
        public async Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct)
        {
            world.LeftInWorktree = (await Autopilot.Core.Git.GitClient.RunAsync(world.Worktree!, ["status", "--porcelain"], ct)).StandardOutput.Trim();
            world.Events.Add("gate");
            world.Gates.Add(evidence);
            world.GateHeads.Add(headCommit);
            world.BaseOfGate = baseCommit;
            world.StrayHiddenInstalled = [.. new[] { "src/Stray.cs", "src/Hidden.cs", "tests/Stray.cs", "node_modules/x/index.js" }.Select(f => File.Exists(Path.Combine(world.Worktree!, f)))];
            var passed = !world.FirstGateFails || world.Gates.Count > 1;
            return new GateInput([], new TestFacts(true, passed, 1, 2, 0, passed ? "ok" : "FAILED Calc.Tests.Add"), evidence);
        }
    }

    private static GateDecision Decide(GateInput input)
    {
        var findings = new List<GateFinding>();
        if (!input.Tests.TestsSucceeded)
        {
            findings.Add(new("tests.pass", "Tests failed."));
        }

        if (input.Evidence.Review?.Verdict != ReviewVerdict.Approve)
        {
            findings.Add(new("evidence.review", "The reviewer did not approve."));
        }

        return new GateDecision(findings.Count == 0 ? GateOutcome.Passed : GateOutcome.Rejected, findings);
    }

    private static async Task<(ImplementResult Result, string RunFolder)> RunAsync(TestRepo repo, World world, AutopilotConfig? config = null, string risk = "low")
    {
        var runner = new FakeAgentRunner((request, _) =>
        {
            if (request.Model == SecondModel)
            {
                world.Events.Add("second opinion");
                return FakeAgentRunner.Answer(new { findings = Array.Empty<object>(), meaningfulWin = "Yes." });
            }

            switch (request.Role)
            {
                case AgentRole.Triage:
                    return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Small.", acceptanceCriteria = new[] { "Add(2, 3) returns 5" }, risk });
                case AgentRole.Implementer:
                    world.Events.Add("implementer " + ++world.ImplementerRuns);
                    world.Worktree = request.WorkingDirectory;
                    var calc = Path.Combine(request.WorkingDirectory, "src", "Calc.cs");
                    var conflict = request.Prompt.Contains("## Files with conflicts", StringComparison.Ordinal);
                    File.WriteAllText(calc, conflict ? world.Resolve!(File.ReadAllText(calc)) : $"public static class Calc {{ /* round {world.ImplementerRuns} */ }}\n");
                    if (world.ImplementerRuns == 1)
                    {
                        world.DuringImplementer?.Invoke(request.WorkingDirectory);
                    }

                    return FakeAgentRunner.Answer(new { summary = "Done.", testsThatProveIt = new[] { "CalcTests.Add" }, doubts = Array.Empty<string>() });
                default:
                    world.Events.Add("reviewer " + ++world.ReviewerRuns);
                    world.ReviewerPrompts.Add(request.Prompt);
                    return FakeAgentRunner.Answer(world.Review(world.ReviewerRuns));
            }
        });
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = config ?? PipelineTests.Config,
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = new Facts(world),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (input, _) => Decide(input),
        });
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);
        return (await pipeline.ImplementAsync("001", CancellationToken.None), ProjectPaths.RunFolder(repo.Root, "001"));
    }

    private static void LandOnMain(TestRepo repo, string file, string text)
    {
        repo.Write(file, text);
        repo.GitAsync("add", "-A").GetAwaiter().GetResult();
        repo.GitAsync("commit", "-q", "-m", "other task").GetAwaiter().GetResult();
    }

    [Fact]
    public async Task The_shipping_risk_of_the_review_after_a_test_fix_replaces_the_earlier_one()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var world = new World();

        var (result, folder) = await RunAsync(repo, world);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(["implementer 1", "reviewer 1", "gate", "implementer 2", "reviewer 2", "gate"], world.Events);
        Assert.Equal("low", world.Gates[0].Review!.ShippingRisk!.Level);
        Assert.Equal("high", world.Gates[1].Review!.ShippingRisk!.Level);
        // It reads only the fix, and rates the whole change.
        Assert.Contains("## Fix diff", world.ReviewerPrompts[1], StringComparison.Ordinal);
        Assert.Contains("+public static class Calc { /* round 2 */ }", world.ReviewerPrompts[1], StringComparison.Ordinal);
        Assert.Contains("for the whole change", world.ReviewerPrompts[1], StringComparison.Ordinal);
        // The record a later delta attempt stands on holds the head that was read.
        var gated = await GatedRecord.LoadAsync(folder);
        Assert.Equal(world.GateHeads[1], gated!.Approved[^1].Head);
        Assert.Equal("high", gated.Approved[^1].Review.ShippingRisk!.Level);
    }

    [Fact]
    public async Task A_reviewer_who_asks_for_changes_in_a_test_fix_gets_them_before_the_gate_builds_again()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var world = new World { Review = run => run == 2 ? AskForChanges() : Approve("low") };

        var (result, _) = await RunAsync(repo, world);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(["implementer 1", "reviewer 1", "gate", "implementer 2", "reviewer 2", "implementer 3", "reviewer 3", "gate"], world.Events);
    }

    [Fact]
    public async Task A_reviewer_who_keeps_asking_for_changes_in_a_test_fix_rejects_the_change()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var world = new World { Review = run => run == 1 ? Approve("low") : AskForChanges() };

        var (result, folder) = await RunAsync(repo, world);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Single(world.Events, e => e == "gate");
        Assert.Null(await GatedRecord.LoadAsync(folder));
    }

    [Fact]
    public async Task The_notes_of_the_first_review_outlive_a_review_of_only_the_fix()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var world = new World { Review = run => run == 1 ? Approve("low", ["src/Calc.cs: a better name"]) : Approve("low", ["src/Calc.cs: a comment"]) };

        await RunAsync(repo, world);

        Assert.Equal(["src/Calc.cs: a better name", "src/Calc.cs: a comment"], world.Gates[1].Review!.Notes);
    }

    [Fact]
    public async Task A_review_of_only_the_fix_does_not_lower_the_shipping_risk()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var world = new World { Review = run => Approve(run == 1 ? "medium" : "low") };

        await RunAsync(repo, world);

        Assert.Equal("medium", world.Gates[1].Review!.ShippingRisk!.Level);
    }

    [Fact]
    public async Task A_late_review_without_an_answer_rejects_the_change()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var world = new World { Review = run => run == 1 ? Approve("low") : new { nonsense = true } };

        var (result, folder) = await RunAsync(repo, world);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Null(await GatedRecord.LoadAsync(folder));
    }

    [Fact]
    public async Task What_an_agent_changed_next_to_conflicts_it_did_not_resolve_is_dropped()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        string? worktree = null;
        var world = new World { FirstGateFails = false };
        world.DuringImplementer = folder =>
        {
            worktree = folder;
            LandOnMain(repo, "src/Calc.cs", "public static class Calc { /* other task */ }\n");
        };
        world.Resolve = text =>
        {
            File.WriteAllText(Path.Combine(worktree!, "src", "Stray.cs"), "class Stray { }\n");
            File.AppendAllText(Path.Combine(worktree!, "tests", "Kept.cs"), "// stray\n");
            // A file the agent also tells git to ignore goes too; an install folder stays.
            File.WriteAllText(Path.Combine(worktree!, "src", "Hidden.cs"), "class Hidden { }\n");
            File.AppendAllText(Path.Combine(worktree!, ".gitignore"), "\nsrc/Hidden.cs\n");
            File.WriteAllText(Path.Combine(worktree!, "tests", ".gitignore"), "Stray.cs\n");
            File.WriteAllText(Path.Combine(worktree!, "tests", "Stray.cs"), "class Stray { }\n");
            Directory.CreateDirectory(Path.Combine(worktree!, "node_modules", "x"));
            File.WriteAllText(Path.Combine(worktree!, "node_modules", "x", "index.js"), "x\n");
            return text; // The markers stay.
        };
        LandOnMain(repo, "tests/Kept.cs", "// kept\n");

        var (result, _) = await RunAsync(repo, world);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(["implementer 1", "reviewer 1", "implementer 2", "gate"], world.Events);
        Assert.Equal(string.Empty, world.LeftInWorktree);
        Assert.Equal([false, false, false, true], world.StrayHiddenInstalled);
        var published = (await repo.Git.GetChangesAsync(world.BaseOfGate!, world.GateHeads[0])).Select(c => c.Path);
        Assert.Equal(["src/Calc.cs"], published);
    }

    [Fact]
    public async Task An_agent_that_commits_the_merge_itself_gets_no_second_merge_commit()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        string? worktree = null;
        var world = new World { FirstGateFails = false };
        world.DuringImplementer = folder =>
        {
            worktree = folder;
            LandOnMain(repo, "src/Calc.cs", "public static class Calc { /* other task */ }\n");
        };
        world.Resolve = _ =>
        {
            const string Resolved = "public static class Calc { /* resolved */ }\n";
            File.WriteAllText(Path.Combine(worktree!, "src", "Calc.cs"), Resolved);
            foreach (var args in (string[][])[["add", "-A"], ["-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "merged by the agent"]])
            {
                Assert.True(GitClient.RunAsync(worktree!, args).GetAwaiter().GetResult().Succeeded);
            }

            return Resolved;
        };

        var (result, _) = await RunAsync(repo, world);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal("merged by the agent", (await GitClient.RunAsync(repo.Root, ["log", "-1", "--format=%s", world.GateHeads[0]])).StandardOutput.Trim());
        Assert.Contains("reviewer 2", world.Events);
    }

    [Fact]
    public async Task A_change_whose_first_gate_passes_is_read_once()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var world = new World { FirstGateFails = false };

        await RunAsync(repo, world);

        Assert.Equal(["implementer 1", "reviewer 1", "gate"], world.Events);
    }

    [Fact]
    public async Task The_second_opinion_is_asked_again_about_the_fixed_change()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var world = new World();
        var config = PipelineTests.Config with { SecondOpinion = new SecondOpinionConfig { Enabled = true, Model = SecondModel } };

        await RunAsync(repo, world, config, risk: "high");

        Assert.Equal(["implementer 1", "reviewer 1", "second opinion", "gate", "implementer 2", "reviewer 2", "second opinion", "gate"], world.Events);
        Assert.NotNull(world.Gates[1].SecondOpinion);
    }

    [Fact]
    public async Task Conflicts_an_agent_resolved_before_the_gate_are_read_with_the_whole_change()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var world = new World { FirstGateFails = false, Resolve = _ => "public static class Calc { /* resolved */ }\n" };
        world.DuringImplementer = _ => LandOnMain(repo, "src/Calc.cs", "public static class Calc { /* other task */ }\n");

        var (result, _) = await RunAsync(repo, world);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(["implementer 1", "reviewer 1", "implementer 2", "reviewer 2", "gate"], world.Events);
        Assert.Contains("+public static class Calc { /* resolved */ }", world.ReviewerPrompts[1], StringComparison.Ordinal);
        Assert.Contains("## Diff", world.ReviewerPrompts[1], StringComparison.Ordinal);
        Assert.Equal("high", world.Gates[0].Review!.ShippingRisk!.Level);
    }

    [Fact]
    public async Task A_base_git_merges_alone_needs_no_new_review_and_is_not_shown_as_the_fix_of_a_later_round()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var world = new World();
        world.DuringImplementer = _ => LandOnMain(repo, "src/Other.cs", "class OtherTask { }\n");

        await RunAsync(repo, world);

        Assert.Equal(["implementer 1", "reviewer 1", "gate", "implementer 2", "reviewer 2", "gate"], world.Events);
        Assert.Contains("round 2", world.ReviewerPrompts[1], StringComparison.Ordinal);
        Assert.DoesNotContain("OtherTask", world.ReviewerPrompts[1], StringComparison.Ordinal);
    }
}
