using System.Text.RegularExpressions;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;

namespace Autopilot.Cli.Tests;

/// <summary>The optional model wording of the review guide: its text appears, the files stay as code chose them, and any failure falls back.</summary>
[Trait("Category", "E2E")]
public sealed class ReviewGuideWordingTests
{
    private sealed class PassingFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "fake log"), evidence));
    }

    private const string ModelText = "Start with the App change, it is the only logic. Also open src/Invented.cs.";

    private static FakeAgentRunner Runner(Func<AgentRunRequest, AgentRunResult>? guide) => new((request, _) =>
    {
        switch (request.Role)
        {
            case AgentRole.Triage:
                return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "It works" }, risk = "low", writePaths = Array.Empty<string>() });
            case AgentRole.Implementer:
                File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", "App.cs"), "public static class App { public static int One => 1; }\n");
                return FakeAgentRunner.Answer(new { summary = "Done.", testsThatProveIt = new[] { "T" }, doubts = Array.Empty<string>() });
            case AgentRole.ReviewGuide:
                return guide!(request);
            default:
                return FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() });
        }
    });

    private static AgentRunResult Failed() => new(false, string.Empty, null, 0, TokenUsage.Zero, TimeSpan.Zero, null, "boom");

    private static async Task<(string Pr, FakeAgentRunner Runner)> RunAsync(bool enabled, Func<AgentRunRequest, AgentRunResult>? guide)
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            ["src/App.cs"] = "public static class App { }\n",
        });
        repo.Write(".autopilot/tasks/001-add.md", "# Speed up the pool master\nMake it fast.\n");
        var runner = Runner(guide);
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = new AutopilotConfig
            {
                Commands = new CommandsConfig { Build = "echo build", Test = "echo test" },
                WritablePaths = ["src/**"],
                ReviewGuide = new ReviewGuideConfig { Enabled = enabled },
            },
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = new PassingFacts(),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
        });

        var summary = await pipeline.RunAsync(limit: null, CancellationToken.None);

        var result = Assert.Single(summary.Implemented);
        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        return (await File.ReadAllTextAsync(Path.Combine(result.Location!, LocalPublisher.PullRequestFileName)), runner);
    }

    private static string Guide(string pr) =>
        pr[pr.IndexOf("## Review guide", StringComparison.Ordinal)..pr.IndexOf("## Work item", StringComparison.Ordinal)];

    private static string[] ListedFiles(string pr) =>
        [.. Regex.Matches(Guide(pr), @"^- `([^`]+)`", RegexOptions.Multiline).Select(m => m.Groups[1].Value)];

    private static AgentRunResult Wording(string text) => FakeAgentRunner.Answer(new { wording = text });

    [Fact]
    public async Task Model_text_appears_in_the_guide_and_the_files_stay_the_ones_code_chose()
    {
        var (withModel, runner) = await RunAsync(true, _ => Wording(ModelText));
        var (code, _) = await RunAsync(false, null);

        Assert.Contains(ModelText, Guide(withModel), StringComparison.Ordinal);
        Assert.Equal(["src/App.cs"], ListedFiles(withModel));
        Assert.Equal(ListedFiles(code), ListedFiles(withModel));
        var request = runner.Requests.Single(r => r.Role == AgentRole.ReviewGuide);
        Assert.Contains("src/App.cs", request.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("public static class", request.Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_call_an_empty_answer_and_a_thrown_error_fall_back_to_the_code_wording()
    {
        var (code, _) = await RunAsync(false, null);

        foreach (Func<AgentRunRequest, AgentRunResult> guide in new Func<AgentRunRequest, AgentRunResult>[]
        {
            _ => Failed(),
            _ => Wording("  \n  "),
            _ => FakeAgentRunner.Answer(new { other = "x" }),
            _ => throw new InvalidOperationException("runner crashed"),
        })
        {
            var (pr, _) = await RunAsync(true, guide);

            Assert.Equal(Guide(code), Guide(pr));
        }
    }

    [Fact]
    public async Task The_step_is_skipped_when_it_is_off()
    {
        var (_, runner) = await RunAsync(false, null);

        Assert.DoesNotContain(runner.Requests, r => r.Role == AgentRole.ReviewGuide);
    }
}
