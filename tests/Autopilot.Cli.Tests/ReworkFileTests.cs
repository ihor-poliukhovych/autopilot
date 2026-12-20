using Autopilot.Cli.Commands;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;

namespace Autopilot.Cli.Tests;

/// <summary>The hidden --rework-file option of 'autopilot implement' (task 213): a run on the task's existing branch.</summary>
[Trait("Category", "E2E")]
public sealed class ReworkFileTests
{
    private sealed class PassingFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 1, 0, string.Empty), evidence));
    }

    private const string Instruction = "Rework the change on its existing branch. Fix exactly these review comments:\n- src/Calc.cs:12 (new side) Rename this to Sum\n- README.md:3 (old side) Say what changed\n";

    private static async Task<(int Exit, string Out, string Err)> RunAsync(CliContext context, params string[] args)
    {
        var exit = await CliApp.RunAsync(args, context);
        return (exit, context.Out.ToString()!, context.Error.ToString()!);
    }

    private static async Task<(TestRepo Repo, List<string> Prompts, Func<CliContext> Context)> SetUpAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n" });
        ConfigLoader.Save(new AutopilotConfig { Commands = new CommandsConfig { Build = "echo ok", Test = "echo ok" }, WritablePaths = ["**"] }, repo.Root);
        repo.Write(".autopilot/tasks/001-hello.md", "# Say hello\nAdd hello.txt.\n");
        var prompts = new List<string>();
        var runner = new FakeAgentRunner((request, _) =>
        {
            switch (request.Role)
            {
                case AgentRole.Triage:
                    return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Trivial.", acceptanceCriteria = new[] { "hello.txt exists" }, risk = "low" });
                case AgentRole.Implementer:
                    prompts.Add(request.Prompt);
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, $"hello{prompts.Count}.txt"), "hello\n");
                    return FakeAgentRunner.Answer(new { summary = "Done.", testsThatProveIt = new[] { "none" }, doubts = Array.Empty<string>() });
                default:
                    return FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() });
            }
        });
        CliContext Context() => new(TextReader.Null, new StringWriter(), new StringWriter())
        {
            RunnerFactory = () => runner,
            FactsCollectorFactory = _ => new PassingFacts(),
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
            WorktreeRoot = repo.WorktreeRoot,
        };

        // A failed step shows what the CLI said, so a failure in setup can be told apart from the behaviour under test.
        var triage = await RunAsync(Context(), "triage", "--project", repo.Root);
        Assert.True(triage.Exit == 0, triage.Out + triage.Err);
        var implement = await RunAsync(Context(), "implement", "001", "--project", repo.Root);
        Assert.True(implement.Exit == 0, implement.Out + implement.Err);
        return (repo, prompts, Context);
    }

    [Fact]
    public async Task Without_the_option_an_existing_branch_still_fails()
    {
        var (repo, _, context) = await SetUpAsync();
        using var _ = repo;

        var again = await RunAsync(context(), "implement", "001", "--project", repo.Root);

        Assert.Equal(1, again.Exit);
        Assert.Contains("already exists", again.Out + again.Err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rework_file_continues_on_the_existing_branch_and_the_text_reaches_the_implementer()
    {
        var (repo, prompts, context) = await SetUpAsync();
        using var _ = repo;
        var file = Path.Combine(repo.Root, "rework.md");
        File.WriteAllText(file, Instruction);
        var before = await repo.Git.GetCommitAsync("autopilot/001");

        var rework = await RunAsync(context(), "implement", "001", "--rework-file", file, "--project", repo.Root);

        Assert.Equal(0, rework.Exit);
        Assert.DoesNotContain("already exists", rework.Out + rework.Err, StringComparison.Ordinal);
        Assert.Equal(2, prompts.Count);
        Assert.Contains("src/Calc.cs:12 (new side) Rename this to Sum", prompts[1], StringComparison.Ordinal);
        Assert.Contains("README.md:3 (old side) Say what changed", prompts[1], StringComparison.Ordinal);
        Assert.True(await repo.Git.IsAncestorAsync(before, "autopilot/001"));
        Assert.NotEqual(before, await repo.Git.GetCommitAsync("autopilot/001"));
    }

    // ADR 0251: a task sent back for red CI continues in its published branch, without a --rework-file.
    [Fact]
    public async Task A_task_sent_back_for_red_ci_works_in_the_same_branch_with_the_failures_as_instruction()
    {
        var (repo, prompts, context) = await SetUpAsync();
        using var _ = repo;
        var folder = Autopilot.Core.Local.ProjectPaths.RunFolder(repo.Root, "001");
        Autopilot.Core.Pool.CiRework.Write(folder, "abc", new Autopilot.Core.Pool.CiReworkRequest("autopilot/001",
            "Fix the failed CI.\n- Failed Shop.Tests.OrderTests.Totals_add_up: expected 3, actual 4"));
        var before = await repo.Git.GetCommitAsync("autopilot/001");

        var again = await RunAsync(context(), "implement", "001", "--project", repo.Root);

        Assert.Equal(0, again.Exit);
        Assert.Equal(2, prompts.Count);
        Assert.Contains("Shop.Tests.OrderTests.Totals_add_up", prompts[1], StringComparison.Ordinal);
        Assert.True(await repo.Git.IsAncestorAsync(before, "autopilot/001"));
        Assert.Null(Autopilot.Core.Pool.CiRework.Read(folder));
    }

    [Fact]
    public async Task Rework_file_that_is_missing_is_a_usage_error()
    {
        var (repo, _, context) = await SetUpAsync();
        using var _ = repo;

        var rework = await RunAsync(context(), "implement", "001", "--rework-file", Path.Combine(repo.Root, "nope.md"), "--project", repo.Root);

        Assert.Equal(2, rework.Exit);
    }

    [Fact]
    public async Task Rework_without_an_existing_branch_fails_clearly()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n" });
        ConfigLoader.Save(new AutopilotConfig { Commands = new CommandsConfig { Build = "echo ok", Test = "echo ok" }, WritablePaths = ["**"] }, repo.Root);
        repo.Write(".autopilot/tasks/001-hello.md", "# Say hello\nAdd hello.txt.\n");
        var runner = new FakeAgentRunner((request, _) => request.Role == AgentRole.Triage
            ? FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Trivial.", acceptanceCriteria = new[] { "hello.txt exists" }, risk = "low" })
            : FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() }));
        CliContext Context() => new(TextReader.Null, new StringWriter(), new StringWriter())
        {
            RunnerFactory = () => runner,
            FactsCollectorFactory = _ => new PassingFacts(),
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
            WorktreeRoot = repo.WorktreeRoot,
        };
        Assert.Equal(0, (await RunAsync(Context(), "triage", "--project", repo.Root)).Exit);
        var file = Path.Combine(repo.Root, "rework.md");
        File.WriteAllText(file, Instruction);

        var rework = await RunAsync(Context(), "implement", "001", "--rework-file", file, "--project", repo.Root);

        Assert.Equal(1, rework.Exit);
        Assert.Contains("needs the existing branch", rework.Out + rework.Err, StringComparison.Ordinal);
    }

    [Fact]
    public void Rework_findings_are_the_bullet_lines_of_the_instruction()
    {
        Assert.Equal(
            ["src/Calc.cs:12 (new side) Rename this to Sum", "README.md:3 (old side) Say what changed"],
            AutopilotPipeline.ReworkFindings(Instruction));
        Assert.Equal(["just fix it"], AutopilotPipeline.ReworkFindings("just fix it\n"));
    }
}
