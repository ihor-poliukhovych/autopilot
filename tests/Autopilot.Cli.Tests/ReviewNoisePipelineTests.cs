using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;

namespace Autopilot.Cli.Tests;

/// <summary>Task 203 in the pipeline: a reviewer answer is checked against the schema and asked for once more; a rejection shows what code dropped. Fake runners only.</summary>
[Trait("Category", "E2E")]
public sealed class ReviewNoisePipelineTests
{
    private sealed class Facts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "fake log"), evidence));
    }

    // Approve passes. Anything else is rejected the way the real gate does: evidence.review, or "No reviewer verdict" without one.
    private static GateDecision Decide(GateInput input, AutopilotConfig config) =>
        input.Evidence.Review?.Verdict == ReviewVerdict.Approve
            ? new GateDecision(GateOutcome.Passed, [])
            : new GateDecision(GateOutcome.Rejected, [new GateFinding("evidence.review", input.Evidence.Review is null ? "No reviewer verdict." : "The reviewer said RequestChanges, not Approve.")]);

    private static FakeAgentRunner Runner(Func<int, AgentRunResult> reviewer)
    {
        var scripted = PipelineTests.ScriptedRunner(reviewerAsksForChanges: false);
        var reviews = 0;
        return new FakeAgentRunner((request, _) =>
            request.Role == AgentRole.Reviewer
                ? reviewer(++reviews)
                : scripted.RunAsync(request, CancellationToken.None).GetAwaiter().GetResult());
    }

    private static async Task<(ImplementResult Result, string RunFolder)> RunAsync(TestRepo repo, IAgentRunner runner)
    {
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = PipelineTests.Config,
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = new Facts(),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = Decide,
        });
        await pipeline.TriageAsync("001", CancellationToken.None);
        return (await pipeline.ImplementAsync("001", CancellationToken.None), ProjectPaths.RunFolder(repo.Root, "001"));
    }

    private static AgentRunResult Approve() => FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() });

    private static AgentRunResult PlainTextFinding() => FakeAgentRunner.Answer(new { verdict = "request-changes", findings = new[] { "src/Calc.cs: off by one" } });

    [Fact]
    public async Task A_reviewer_answer_that_fails_the_schema_is_asked_for_again_once_and_the_second_answer_counts()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var runner = Runner(n => n == 1 ? PlainTextFinding() : Approve());

        var (result, _) = await RunAsync(repo, runner);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        var reviews = runner.Requests.Where(r => r.Role == AgentRole.Reviewer).ToList();
        Assert.Equal(2, reviews.Count);
        Assert.Contains("Your previous answer was rejected", reviews[1].Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Your previous answer was rejected", reviews[0].Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reviewer_answer_that_fails_the_schema_twice_is_no_verdict_and_the_gate_rejects_it()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var runner = Runner(_ => PlainTextFinding());

        var (result, folder) = await RunAsync(repo, runner);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        // One ask and one repeat per review round, never a third.
        Assert.Equal(0, runner.Requests.Count(r => r.Role == AgentRole.Reviewer) % 2);
        Assert.Contains("evidence.review", File.ReadAllText(Path.Combine(folder, "REJECTED.md")), StringComparison.Ordinal);
        Assert.Contains(result.Decision!.Findings, f => f.Message == "No reviewer verdict.");
    }

    [Fact]
    public async Task A_request_changes_whose_findings_were_all_dropped_still_rejects_and_the_rejection_lists_them_with_the_reason()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var runner = Runner(_ => FakeAgentRunner.Answer(new
        {
            verdict = "request-changes",
            findings = new[]
            {
                new { severity = "major", file = "src/Calc.cs", line = 1, text = "Consider renaming this variable.", scenario = (string?)"Reads badly.", fix = "Rename it." },
                new { severity = "major", file = "src/Calc.cs", line = 1, text = "The sum is wrong.", scenario = (string?)null, fix = "Fix it." },
            },
        }));

        var (result, folder) = await RunAsync(repo, runner);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        var rejected = File.ReadAllText(Path.Combine(folder, "REJECTED.md"));
        Assert.Contains("## Reviewer findings dropped by code", rejected, StringComparison.Ordinal);
        Assert.Contains("(dropped: style or formatting, which linters and analyzers cover)", rejected, StringComparison.Ordinal);
        Assert.Contains("(dropped: no failing scenario or rule id)", rejected, StringComparison.Ordinal);
        // The dropped findings are not "Reviewer findings": nothing asks the implementer to fix them.
        Assert.DoesNotContain("## Reviewer findings\n", rejected.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("The reviewer's findings that code dropped", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dropped_findings_of_an_approving_review_are_shown_in_the_draft_and_do_not_block()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var runner = Runner(_ => FakeAgentRunner.Answer(new
        {
            verdict = "approve",
            findings = new[] { new { severity = "minor", file = "src/Calc.cs", line = 1, text = "Unused import System.Linq.", scenario = "Warning.", fix = "Remove it." } },
        }));

        var (result, folder) = await RunAsync(repo, runner);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        var pr = File.ReadAllText(Path.Combine(folder, "PULL_REQUEST.md"));
        Assert.Contains("### Reviewer findings dropped by code (not posted)", pr, StringComparison.Ordinal);
        Assert.Contains("Unused import System.Linq.", pr, StringComparison.Ordinal);
    }
}
