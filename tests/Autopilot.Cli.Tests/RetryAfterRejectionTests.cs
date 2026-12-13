using Autopilot.Cli.Commands;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;

namespace Autopilot.Cli.Tests;

/// <summary>A retry after a gate rejection (task 1041): the rejected run's own branch is kept, not a reason to fail.</summary>
[Trait("Category", "E2E")]
public sealed class RetryAfterRejectionTests
{
    private sealed class PassingFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 1, 0, string.Empty), evidence));
    }

    private static async Task<(int Exit, string Out, string Err)> RunAsync(CliContext context, params string[] args)
    {
        var exit = await CliApp.RunAsync(args, context);
        return (exit, context.Out.ToString()!, context.Error.ToString()!);
    }

    [Fact]
    public async Task A_retry_after_a_rejection_keeps_the_old_branch_and_starts_again()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n" });
        ConfigLoader.Save(new AutopilotConfig { Commands = new CommandsConfig { Build = "echo ok", Test = "echo ok" }, WritablePaths = ["**"] }, repo.Root);
        repo.Write(".autopilot/tasks/001-hello.md", "# Say hello\nAdd hello.txt.\n");
        var runner = new FakeAgentRunner((request, _) => request.Role switch
        {
            AgentRole.Triage => FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Trivial.", acceptanceCriteria = new[] { "hello.txt exists" }, risk = "low" }),
            AgentRole.Implementer => Implement(request),
            _ => FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() }),
        });
        var reject = true;
        CliContext Context() => new(TextReader.Null, new StringWriter(), new StringWriter())
        {
            RunnerFactory = () => runner,
            FactsCollectorFactory = _ => new PassingFacts(),
            EvaluateGate = (_, _) => reject
                ? new GateDecision(GateOutcome.Rejected, [new GateFinding("test.rule", "Rejected on purpose.")])
                : new GateDecision(GateOutcome.Passed, []),
            WorktreeRoot = repo.WorktreeRoot,
        };

        var triage = await RunAsync(Context(), "triage", "--project", repo.Root);
        Assert.True(triage.Exit == 0, triage.Out + triage.Err);
        var first = await RunAsync(Context(), "implement", "001", "--project", repo.Root);
        Assert.NotEqual(0, first.Exit);
        Assert.True(await repo.Git.BranchExistsAsync("autopilot/001"));

        reject = false;
        var retry = await RunAsync(Context(), "implement", "001", "--project", repo.Root);

        Assert.True(retry.Exit == 0, retry.Out + retry.Err);
        Assert.DoesNotContain("already exists", retry.Out + retry.Err, StringComparison.Ordinal);
        Assert.True(await repo.Git.BranchExistsAsync("autopilot/001-attempt-1"));
    }

    private static AgentRunResult Implement(AgentRunRequest request)
    {
        File.WriteAllText(Path.Combine(request.WorkingDirectory, "hello.txt"), "hello\n");
        return FakeAgentRunner.Answer(new { summary = "Done.", testsThatProveIt = new[] { "none" }, doubts = Array.Empty<string>() });
    }
}
