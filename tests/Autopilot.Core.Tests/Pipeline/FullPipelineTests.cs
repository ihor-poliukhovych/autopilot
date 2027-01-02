using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using static Autopilot.Core.Tests.Pipeline.GreenTestStepTests;

namespace Autopilot.Core.Tests.Pipeline;

/// <summary>
/// The "full" pipeline end to end (issue 473, ADR 0152): red test, fix, green test, two deep review rounds, the gate with
/// the security detectors, the pool-branch hand-off and the recheck that ends the run with the published result.
/// </summary>
public sealed class FullPipelineTests
{
    private static readonly object Finding = new
    {
        severity = "major",
        file = "src/Calc.cs",
        line = 1,
        text = "handle overflow",
        scenario = "Add(int.MaxValue, 1) wraps around, so a caller gets a negative sum.",
        fix = "Use checked arithmetic in Add.",
    };

    private static readonly AutopilotConfig Config = new()
    {
        Pipeline = PipelineRegistry.Full,
        Commands = new CommandsConfig { Build = "fake build", Test = "fake test" },
        WritablePaths = ["src/**", "tests/**"],
    };

    // The red check after the red-test step: one new test fails, so red is proven.
    private sealed class RedRunner : ITestRunner
    {
        public Task<SliceCommandResult?> BuildAsync(string worktree, CancellationToken ct) => Task.FromResult<SliceCommandResult?>(new SliceCommandResult(true, "built"));

        public Task<SliceCommandResult?> TestAsync(string worktree, CancellationToken ct) =>
            Task.FromResult<SliceCommandResult?>(new SliceCommandResult(false, "  Failed NewTests.Add [3 ms]\nFailed!  - Failed: 1, Passed: 0, Skipped: 0, Total: 1"));
    }

    private sealed record Setup(Repo Repo, AutopilotPipeline Pipeline, List<AgentRunRequest> Requests, AgentRunStore Store);

    /// <summary>
    /// A project on "full". The reviewer answers from <paramref name="verdicts"/> in order (approve after the list); each
    /// implementer round after the first writes one more line into src/Calc.cs, the first writes <paramref name="code"/>.
    /// <paramref name="reviewerAnswer"/> can answer a reviewer run by its number (from 0) instead; null leaves it to the verdicts.
    /// </summary>
    private static async Task<Setup> CreateAsync(string[] verdicts, string code = "public static class Calc { public static int Add(int a, int b) => a + b; }\n", string codePath = "src/Calc.cs", Func<AutopilotConfig, PipelineDefinition>? resolve = null, TextWriter? log = null, bool reviewerMess = false, Func<int, AgentRunResult?>? reviewerAnswer = null)
    {
        var repo = new Repo();
        await repo.InitAsync(new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            ["src/Calc.cs"] = "public static class Calc { }\n",
        });
        repo.Write(".autopilot/tasks/001-add.md", "# Add numbers\nCalc.Add(a, b) should return a + b.\n");

        var requests = new List<AgentRunRequest>();
        var reviews = 0;
        var implementerRounds = 0;
        var runner = new ScriptedAgent(request =>
        {
            requests.Add(request);
            switch (request.Role)
            {
                case AgentRole.Triage:
                    return ScriptedAgent.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "Add(2, 3) returns 5" }, risk = "low" });
                case AgentRole.RedTest:
                    Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "tests"));
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "tests", "NewTests.cs"), "public class NewTests { [Fact] public void Add() => Assert.Equal(5, Calc.Add(2, 3)); }\n");
                    return ScriptedAgent.Answer(new { summary = "Wrote the red test.", testsThatProveIt = new[] { "NewTests.Add" }, doubts = Array.Empty<string>() });
                case AgentRole.Implementer:
                    var path = Path.Combine([request.WorkingDirectory, .. (implementerRounds++ == 0 ? codePath : "src/Calc.cs").Split('/')]);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    if (implementerRounds == 1)
                    {
                        File.WriteAllText(path, code);
                    }
                    else
                    {
                        File.AppendAllText(path, $"// fix round {implementerRounds}\n");
                    }

                    return ScriptedAgent.Answer(new { summary = "Added Calc.Add.", testsThatProveIt = new[] { "NewTests.Add" }, doubts = Array.Empty<string>() });
                case AgentRole.Reviewer:
                    if (reviewerMess)
                    {
                        // A reviewer only reads, but this one builds into a folder and edits a tracked file.
                        Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "dist-review", "fonts"));
                        File.WriteAllText(Path.Combine(request.WorkingDirectory, "dist-review", "fonts", "a.woff"), "x");
                        File.AppendAllText(Path.Combine(request.WorkingDirectory, "src", "Calc.cs"), "// reviewer was here\n");
                    }

                    if (reviewerAnswer?.Invoke(reviews) is { } given)
                    {
                        reviews++;
                        return given;
                    }

                    var verdict = reviews < verdicts.Length ? verdicts[reviews] : "approve";
                    reviews++;
                    return verdict == "approve"
                        ? ScriptedAgent.Answer(new { verdict = "approve", findings = Array.Empty<string>() })
                        : ScriptedAgent.Answer(new { verdict = "request-changes", findings = new[] { Finding } });
                default:
                    return ScriptedAgent.Answer(new { verdict = "approve", findings = Array.Empty<string>() });
            }
        });

        var store = new AgentRunStore(new Autopilot.Core.Workspace.Workspace(Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12])), "demo");
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = Config,
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Log = log,
            Git = repo.Git,
            Facts = new PassingFacts(),
            WorktreeRoot = repo.WorktreeRoot,
            // The gate passes on an approving review: what it adds on top is the security detectors' own finding.
            EvaluateGate = (input, _) => input.Evidence.Review?.Verdict == ReviewVerdict.Approve
                ? new GateDecision(GateOutcome.Passed, [])
                : new GateDecision(GateOutcome.Rejected, [new GateFinding("evidence.review", "The reviewer did not approve.")]),
            TestRunner = new RedRunner(),
            RunSliceCommand = (_, _, _) => Task.FromResult(new SliceCommandResult(true, "ok")),
            ResolvePipeline = resolve ?? PipelineRegistry.Resolve,
        })
        {
            AgentRunRecorder = new AgentRunRecorder(store),
        };

        await pipeline.TriageAsync("001", CancellationToken.None);
        requests.Clear();
        return new Setup(repo, pipeline, requests, store);
    }

    private static AgentRole[] Roles(Setup setup) => [.. setup.Requests.Select(r => r.Role)];

    [Fact]
    public async Task A_task_on_full_runs_red_fix_green_two_deep_review_rounds_the_gate_and_is_published_for_the_pool()
    {
        var setup = await CreateAsync(["request-changes"]);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal("autopilot/001", result.BranchName);
        Assert.Contains("builds and tests the merge result", result.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), "PULL_REQUEST.md")));

        // Round 1 asked for changes and its fix round followed; round 2 read the fix and approved. Both reviews are deep.
        Assert.Equal([AgentRole.RedTest, AgentRole.Implementer, AgentRole.Reviewer, AgentRole.Implementer, AgentRole.Reviewer], Roles(setup));
        Assert.All(setup.Requests.Where(r => r.Role == AgentRole.Reviewer), r => Assert.Contains("Review in depth", r.Prompt, StringComparison.Ordinal));
        Assert.Contains("handle overflow", setup.Requests[3].Prompt, StringComparison.Ordinal);

        string[] shown = [AgentRunRoles.RedTest, AutopilotPipeline.FixStepId, AgentRunRoles.Builder, AgentRunRoles.GreenTest, AgentRunRoles.Reviewer, AgentRunRoles.Approve, AgentRunRoles.DraftPr];
        Assert.Equal(
            [AgentRunRoles.RedTest, AutopilotPipeline.FixStepId, AgentRunRoles.GreenTest, AgentRunRoles.Reviewer, AgentRunRoles.Builder, AgentRunRoles.Reviewer, AgentRunRoles.Approve, AgentRunRoles.DraftPr],
            setup.Store.ForTask("001").Select(r => r.Role).Where(shown.Contains));
        // The second round numbers its review after the fix round of the first.
        Assert.Equal([1, 2], setup.Store.ForTask("001").Where(r => r.Role == AgentRunRoles.Reviewer).Select(r => r.Round ?? 0));
        // #495: each round stores its verdict and its number of blocking findings on its own step, for the Pipeline panel.
        Assert.Equal([$"{ReviewerOutcomes.ChangesAsked}:1 finding", $"{ReviewerOutcomes.Approved}:0 findings"],
            setup.Store.ForTask("001").Where(r => r.Role == AgentRunRoles.Reviewer).Select(r => $"{r.Outcome}:{r.Details}"));
    }

    [Fact]
    public async Task What_a_reviewer_leaves_in_the_worktree_is_removed_and_never_reaches_the_fix_round_commit()
    {
        using var log = new StringWriter();
        var setup = await CreateAsync(["request-changes"], log: log, reviewerMess: true);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Empty(await repo.Git.ListFilesAtAsync("autopilot/001", "dist-review"));
        var calc = await repo.Git.ReadFileAtAsync("autopilot/001", "src/Calc.cs");
        Assert.DoesNotContain("reviewer was here", calc, StringComparison.Ordinal);
        Assert.Contains("fix round 2", calc, StringComparison.Ordinal);
        var text = log.ToString();
        Assert.Contains("001: the reviewer left changes in the worktree", text, StringComparison.Ordinal);
        Assert.Contains("dist-review/fonts/a.woff", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_the_second_reviewer_run_after_an_invalid_answer_leaves_is_removed_too()
    {
        using var log = new StringWriter();
        // The first answer is not valid and leaves nothing; only the run that is asked once more makes the mess.
        string? worktree = null;
        var setup = await CreateAsync([], log: log, reviewerAnswer: run =>
        {
            if (run == 0)
            {
                return ScriptedAgent.Answer(new { verdict = "no such verdict" });
            }

            if (run == 1)
            {
                File.WriteAllText(Path.Combine(worktree!, "second-run.txt"), "x");
            }

            return null;
        });
        using var repo = setup.Repo;
        worktree = Path.Combine(repo.WorktreeRoot, "001");

        await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        var text = log.ToString();
        Assert.Contains("asking once more", text, StringComparison.Ordinal);
        Assert.Contains("001: the reviewer left changes in the worktree; removed or restored: second-run.txt", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_a_reviewer_that_fails_or_is_cancelled_leaves_is_not_saved_with_the_task(bool cancelled)
    {
        using var log = new StringWriter();
        using var stop = new CancellationTokenSource();
        var setup = await CreateAsync([], log: log, reviewerMess: true, reviewerAnswer: _ =>
        {
            if (cancelled)
            {
                stop.Cancel();
                throw new OperationCanceledException(stop.Token);
            }

            return ScriptedAgent.Answer(new { }) with { Succeeded = false, Error = "the agent crashed" };
        });
        using var repo = setup.Repo;

        if (cancelled)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => setup.Pipeline.ImplementAsync("001", stop.Token));
        }
        else
        {
            await setup.Pipeline.ImplementAsync("001", stop.Token);
        }

        Assert.Contains("001: the reviewer left changes in the worktree", log.ToString(), StringComparison.Ordinal);
        Assert.Empty(await repo.Git.ListFilesAtAsync("autopilot/001", "dist-review"));
        Assert.DoesNotContain("reviewer was here", await repo.Git.ReadFileAtAsync("autopilot/001", "src/Calc.cs"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_a_pool_run_writes_a_recheck_progress_line(bool pool)
    {
        using var log = new StringWriter();
        var setup = await CreateAsync([], log: log);
        using var repo = setup.Repo;
        if (pool)
        {
            setup.Pipeline.StageReporter = (_, _) => { };
        }

        await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(pool, log.ToString().Contains("001: recheck:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task When_round_1_approves_round_2_does_not_read_the_same_head_again()
    {
        var setup = await CreateAsync([]);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal([AgentRole.RedTest, AgentRole.Implementer, AgentRole.Reviewer], Roles(setup));
    }

    [Fact]
    public async Task When_round_2_still_asks_for_changes_it_gets_one_fix_round_and_reviews_again()
    {
        var setup = await CreateAsync(["request-changes", "request-changes"]);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(
            [AgentRole.RedTest, AgentRole.Implementer, AgentRole.Reviewer, AgentRole.Implementer, AgentRole.Reviewer, AgentRole.Implementer, AgentRole.Reviewer],
            Roles(setup));
    }

    [Fact]
    public async Task A_secret_the_change_adds_outside_the_tests_makes_the_gate_reject_it_for_a_person()
    {
        var setup = await CreateAsync([], code: "public static class Settings { public const string Password = \"hunter2-real\"; }\n", codePath: "src/Settings.cs");
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        var finding = Assert.Single(result.Decision!.Findings);
        Assert.Equal("security.secret", finding.RuleId);
        Assert.True(finding.HighRisk);
        Assert.Contains("security.secret", File.ReadAllText(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), "gate-log.txt")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_recheck_step_without_a_pool_branch_step_before_it_fails_with_a_reason()
    {
        // The simple pipeline with its draft-pr step replaced by recheck: nothing was published to hand over.
        static PipelineDefinition Broken(AutopilotConfig config)
        {
            var simple = PipelineRegistry.Resolve(config with { Pipeline = PipelineRegistry.Simple });
            return simple with
            {
                Stages = [.. simple.Stages.Select(s => s with { Steps = [.. s.Steps.Select(st => st.Id == "draft-pr" ? new PipelineStep("recheck", "Recheck") : st)] })],
            };
        }

        var setup = await CreateAsync([], resolve: Broken);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Failed, result.Outcome);
        Assert.Contains("pool-branch", result.Message, StringComparison.Ordinal);
    }
}
