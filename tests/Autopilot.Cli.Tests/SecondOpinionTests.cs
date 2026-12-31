using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;

namespace Autopilot.Cli.Tests;

/// <summary>The optional second opinion: advisory, read-only, on another model, only above the configured risk. Fake runners only.</summary>
[Trait("Category", "E2E")]
public sealed class SecondOpinionTests
{
    private const string SecondModel = "second-model";

    private sealed class RecordingFacts : IGateFactsCollector
    {
        public List<Evidence> Evidence { get; } = [];

        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct)
        {
            Evidence.Add(evidence);
            return Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "fake log"), evidence));
        }
    }

    private static AutopilotConfig WithSecondOpinion(SecondOpinionConfig setting) => PipelineTests.Config with { SecondOpinion = setting };

    /// <summary>The scripted runner of the pipeline tests, with the triage risk set and the second opinion answered by <paramref name="second"/>.</summary>
    private static FakeAgentRunner Runner(string risk, Func<AgentRunResult> second)
    {
        var scripted = PipelineTests.ScriptedRunner(reviewerAsksForChanges: false);
        return new FakeAgentRunner((request, _) =>
        {
            if (request.Model == SecondModel)
            {
                return second();
            }

            return request.Role == AgentRole.Triage
                ? FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "Add(2, 3) returns 5" }, risk })
                : scripted.RunAsync(request, CancellationToken.None).GetAwaiter().GetResult();
        });
    }

    private static async Task<(ImplementResult Result, RecordingFacts Facts, string RunFolder)> RunAsync(TestRepo repo, AutopilotConfig config, IAgentRunner runner, Func<TimeSpan, CancellationToken, Task>? wait = null)
    {
        var facts = new RecordingFacts();
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = config,
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = facts,
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
            SecondOpinionWait = wait,
        });
        await pipeline.TriageAsync("001", CancellationToken.None);
        var result = await pipeline.ImplementAsync("001", CancellationToken.None);
        return (result, facts, ProjectPaths.RunFolder(repo.Root, "001"));
    }

    private static AgentRunResult Findings(params object[] findings) => FakeAgentRunner.Answer(new { findings, meaningfulWin = "Yes, it adds Add.", mergeRisk = "  " });

    [Fact]
    public async Task Off_by_default_no_second_opinion_runs_even_for_a_high_risk_task()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var runner = Runner("high", () => throw new InvalidOperationException("must not run"));

        var (result, _, folder) = await RunAsync(repo, PipelineTests.Config, runner);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.DoesNotContain(runner.Requests, r => r.Model == SecondModel);
        Assert.False(File.Exists(Path.Combine(folder, AutopilotPipeline.SecondOpinionFileName)));
        Assert.DoesNotContain("Second opinion", File.ReadAllText(Path.Combine(folder, "PULL_REQUEST.md")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Below_the_threshold_the_second_opinion_does_not_run()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var runner = Runner("medium", () => throw new InvalidOperationException("must not run"));

        var (result, _, _) = await RunAsync(repo, WithSecondOpinion(new SecondOpinionConfig { Enabled = true, Model = SecondModel }), runner);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.DoesNotContain(runner.Requests, r => r.Model == SecondModel);
    }

    [Fact]
    public async Task At_the_threshold_it_runs_read_only_on_the_configured_model_and_shows_cited_findings_without_touching_the_verdict()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var runner = Runner("high", () => Findings(
            new { file = "src/Calc.cs", line = 1, text = "Add overflows for large ints.", scenario = "Add(int.MaxValue, 1) wraps to a negative number.", fix = "Use a checked addition." },
            new { file = "src/Calc.cs", line = 3, text = "Might be slow." , scenario = "n/a", fix = "Cache it." },
            new { file = "src/Calc.cs", line = 4, text = "Add returns the wrong sum." , fix = "Fix it." },
            new { file = "src/Calc.cs", line = 0, text = "No real line." },
            new { file = "", line = 2, text = "No file." }));

        var (result, facts, folder) = await RunAsync(repo, WithSecondOpinion(new SecondOpinionConfig { Enabled = true, Model = SecondModel }), runner);

        // The verdict is the first reviewer's: approve, so the run is published whatever the second opinion says.
        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        var request = Assert.Single(runner.Requests, r => r.Model == SecondModel);
        Assert.Empty(request.WritablePaths);
        Assert.Equal(["Read", "Grep", "Glob"], request.RoleConfig.AllowedTools);
        Assert.Empty(request.RoleConfig.AllowedCommands);
        Assert.Contains("second-opinion reviewer", request.SystemPrompt, StringComparison.Ordinal);

        var pr = File.ReadAllText(Path.Combine(folder, "PULL_REQUEST.md"));
        Assert.Contains("## Second opinion (advice only)", pr, StringComparison.Ordinal);
        Assert.Contains("`src/Calc.cs:1`: Add overflows for large ints. Fails when: Add(int.MaxValue, 1) wraps to a negative number. Fix: Use a checked addition.", pr, StringComparison.Ordinal);
        Assert.Contains("- Meaningful win? Yes, it adds Add.", pr, StringComparison.Ordinal);
        Assert.Contains("- Risk of merging now? not answered", pr, StringComparison.Ordinal);
        Assert.Contains("- More complexity than it is worth? not answered", pr, StringComparison.Ordinal);
        Assert.DoesNotContain("Might be slow.", pr, StringComparison.Ordinal);
        Assert.DoesNotContain("Add returns the wrong sum.", pr, StringComparison.Ordinal);
        Assert.DoesNotContain("No real line.", pr, StringComparison.Ordinal);
        Assert.DoesNotContain("No file.", pr, StringComparison.Ordinal);
        Assert.Contains("\"line\": 1", File.ReadAllText(Path.Combine(folder, AutopilotPipeline.SecondOpinionFileName)), StringComparison.Ordinal);

        // The gate got the first reviewer's verdict unchanged, and the opinion rides along as evidence it does not read.
        var evidence = Assert.Single(facts.Evidence);
        Assert.Equal(ReviewVerdict.Approve, evidence.Review?.Verdict);
        Assert.Single(evidence.SecondOpinion!.Findings);
    }

    [Fact]
    public async Task A_second_opinion_whose_model_is_unavailable_is_shown_as_not_run_with_the_reason_and_no_other_model_is_called()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var runner = Runner("high", () => new AgentRunResult(false, string.Empty, null, 0, TokenUsage.Zero, TimeSpan.Zero, SecondModel, "model unavailable"));

        var (result, facts, folder) = await RunAsync(repo, WithSecondOpinion(new SecondOpinionConfig { Enabled = true, Model = SecondModel, MinRisk = RiskLevel.Medium }), runner);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Null(Assert.Single(facts.Evidence).SecondOpinion);
        var evidence = Assert.Single(facts.Evidence);
        Assert.Contains("model unavailable", evidence.SecondOpinionNotRun!.Reason, StringComparison.Ordinal);
        Assert.Contains("Second opinion: not run: the agent run failed: model unavailable", File.ReadAllText(Path.Combine(folder, "PULL_REQUEST.md")), StringComparison.Ordinal);
        Assert.Contains("\"notRun\": true", File.ReadAllText(Path.Combine(folder, AutopilotPipeline.SecondOpinionFileName)), StringComparison.Ordinal);
        // Only the configured model was asked, once; no other model took its place.
        Assert.Single(runner.Requests, r => r.Model == SecondModel);
        Assert.DoesNotContain(runner.Requests, r => r.SystemPrompt.Contains("second-opinion reviewer", StringComparison.Ordinal) && r.Model != SecondModel);
        // And auto-merge is held for it (ADR 0247).
        var why = Autopilot.Core.PullRequests.AutoMergeRules.WhyNot(new Autopilot.Core.PullRequests.AutoMergeOptions(true, [], []), "001", string.Empty, [], string.Empty, string.Empty, evidence.SecondOpinionNotRun);
        Assert.Contains("Second opinion: not run", why, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_opinion_whose_output_cannot_be_parsed_is_shown_as_not_run()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var runner = Runner("high", () => new AgentRunResult(true, "I think it looks fine.", null, 0, TokenUsage.Zero, TimeSpan.Zero, SecondModel, null));

        var (_, facts, folder) = await RunAsync(repo, WithSecondOpinion(new SecondOpinionConfig { Enabled = true, Model = SecondModel }), runner);

        Assert.Contains("could not be parsed", Assert.Single(facts.Evidence).SecondOpinionNotRun!.Reason, StringComparison.Ordinal);
        Assert.Contains("Second opinion: not run: the output could not be parsed", File.ReadAllText(Path.Combine(folder, "PULL_REQUEST.md")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task After_a_usage_limit_the_second_opinion_is_retried_once_after_the_reset_and_its_result_replaces_not_run()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var calls = 0;
        var runner = Runner("high", () => ++calls == 1
            ? new AgentRunResult(false, string.Empty, null, 0, TokenUsage.Zero, TimeSpan.Zero, SecondModel, "You've hit your 5-hour limit")
            : Findings());
        var waits = new List<TimeSpan>();

        var (_, facts, folder) = await RunAsync(repo, WithSecondOpinion(new SecondOpinionConfig { Enabled = true, Model = SecondModel }), runner,
            (span, _) => { waits.Add(span); return Task.CompletedTask; });

        Assert.Equal(2, calls);
        Assert.Single(waits);
        var evidence = Assert.Single(facts.Evidence);
        Assert.Null(evidence.SecondOpinionNotRun);
        Assert.NotNull(evidence.SecondOpinion);
        Assert.Contains("It found nothing to report.", File.ReadAllText(Path.Combine(folder, "PULL_REQUEST.md")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_opinion_that_hits_the_limit_again_stays_not_run_after_one_retry()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var calls = 0;
        var runner = Runner("high", () =>
        {
            calls++;
            return new AgentRunResult(false, string.Empty, null, 0, TokenUsage.Zero, TimeSpan.Zero, SecondModel, "You've hit your 5-hour limit");
        });

        var (_, facts, folder) = await RunAsync(repo, WithSecondOpinion(new SecondOpinionConfig { Enabled = true, Model = SecondModel }), runner, (_, _) => Task.CompletedTask);

        Assert.Equal(2, calls);
        Assert.Equal("the usage limit is reached", Assert.Single(facts.Evidence).SecondOpinionNotRun!.Reason);
        Assert.Contains("Second opinion: not run: the usage limit is reached", File.ReadAllText(Path.Combine(folder, "PULL_REQUEST.md")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_list_is_shown_as_nothing_to_report()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var runner = Runner("high", () => Findings());

        var (_, _, folder) = await RunAsync(repo, WithSecondOpinion(new SecondOpinionConfig { Enabled = true, Model = SecondModel }), runner);

        Assert.Contains("It found nothing to report.", File.ReadAllText(Path.Combine(folder, "PULL_REQUEST.md")), StringComparison.Ordinal);
    }
}
