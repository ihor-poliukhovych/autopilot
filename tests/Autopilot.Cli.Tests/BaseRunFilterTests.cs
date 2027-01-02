using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Process;
using Autopilot.Core.PullRequests;
using FakeLauncher = Autopilot.Cli.Tests.CommandLineLimitGateTests.FakeLauncher;

namespace Autopilot.Cli.Tests;

/// <summary>
/// The run of new tests on the base keeps the filter of <c>commands.test</c>: a test that the branch run never runs cannot prove
/// the change by failing on the base (ADR 0191).
/// </summary>
public sealed class BaseRunFilterTests
{
    private const string Filtered = "dotnet test --filter \"Category!=E2E\"";

    /// <summary>Runs the named classes as the test platform would: a class of the E2E category only when no filter leaves it out.</summary>
    private sealed class Platform : IProcessLauncher
    {
        public string[] FailOnBase { get; init; } = [];

        public Task<ProcessResult> RunShellAsync(ShellLaunch launch, CancellationToken ct)
        {
            var command = launch.CommandLine;
            var twice = command.Split("--filter").Length > 2;
            if (!command.StartsWith("dotnet test", StringComparison.Ordinal) || twice)
            {
                return Task.FromResult(Ended(twice ? 1 : 0));
            }

            var tests = FakeLauncher.Classes(command)
                .Where(c => !c.EndsWith("E2ETests", StringComparison.Ordinal) || !command.Contains("Category!=E2E", StringComparison.Ordinal)).ToList();
            var named = command.Contains("FullyQualifiedName~", StringComparison.Ordinal);
            var failed = tests.Where(FailOnBase.Contains).ToList();
            var results = named ? tests.Select(c => ($"Demo.Tests.{c}.Works", failed.Contains(c) ? "Failed" : "Passed")) : [("Demo.Tests.Old.Works", "Passed")];
            var folder = FakeLauncher.ResultsFolder(command);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "result.trx"), $"""
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <ResultSummary><Counters total="{results.Count()}" failed="{failed.Count}" notExecuted="0" /></ResultSummary>
                  <Results>{string.Concat(results.Select(t => $"<UnitTestResult testName=\"{t.Item1}\" outcome=\"{t.Item2}\" />"))}</Results>
                </TestRun>
                """);
            return Task.FromResult(Ended(failed.Count > 0 ? 1 : 0));
        }

        private static ProcessResult Ended(int exitCode) => new(exitCode, "ran", string.Empty, "ran", false, TimeSpan.Zero);
    }

    private static async Task<(List<string> Outcomes, List<GateFinding> Findings, List<GateFinding> Warnings)> JudgeAsync(string testCommand, string[] classes, params string[] failOnBase)
    {
        var (outcomes, decision) = await DecideAsync(testCommand, classes, failOnBase);
        static List<GateFinding> Rule(IEnumerable<GateFinding> all) => [.. all.Where(f => f.RuleId == MergeGate.TestChangeRule)];
        return (outcomes, Rule(decision.Findings), Rule(decision.Warnings));
    }

    private static async Task<(List<string> Outcomes, GateDecision Decision)> DecideAsync(string testCommand, string[] classes, string[] failOnBase)
    {
        using var repo = await TestRepo.CreateAsync();
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("src/Code.cs", "class Code { }\n");
        foreach (var name in classes)
        {
            repo.Write($"tests/Demo.Tests/{name}.cs", $"namespace Demo.Tests; public class {name} {{ [Fact] public void Works() {{ }} }}\n");
        }

        var head = (await repo.Git.CommitAllAsync(repo.Root, "change code and tests"))!;
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "build", Test = testCommand } };
        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { Launcher = new Platform { FailOnBase = failOnBase } }
            .CollectAsync("001", baseCommit, head, new Evidence("001", null, null, null), CancellationToken.None);
        return ([.. classes.Select(c => input.Tests.NewTestsOnBase?.Single(r => r.ClassName == c).Outcome.ToString() ?? "no run")], MergeGate.Evaluate(input, config));
    }

    [Fact]
    public async Task A_class_that_the_projects_filter_leaves_out_is_no_proof_and_the_gate_warns()
    {
        var (outcomes, findings, warnings) = await JudgeAsync(Filtered, ["NewE2ETests"], "NewE2ETests");

        Assert.Equal([nameof(BaseTestOutcome.NotRunOnBase)], outcomes);
        Assert.Empty(findings);
        var warning = Assert.Single(warnings).Message;
        Assert.Contains("NewE2ETests", warning, StringComparison.Ordinal);
        Assert.Contains("only checked that a line was added", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_class_that_ran_and_failed_proves_the_change_and_the_one_left_out_is_still_named()
    {
        var (outcomes, findings, warnings) = await JudgeAsync(Filtered, ["FixTests", "NewE2ETests"], "FixTests", "NewE2ETests");

        Assert.Equal([nameof(BaseTestOutcome.FailsOnBase), nameof(BaseTestOutcome.NotRunOnBase)], outcomes);
        Assert.Empty(findings);
        Assert.DoesNotContain("FixTests", Assert.Single(warnings).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_class_that_passes_on_the_base_next_to_one_left_out_holds_the_change_for_a_person()
    {
        var (outcomes, decision) = await DecideAsync(Filtered, ["NoopTests", "NewE2ETests"], ["NewE2ETests"]);

        Assert.Equal([nameof(BaseTestOutcome.PassesOnBase), nameof(BaseTestOutcome.NotRunOnBase)], outcomes);
        Assert.Equal(MergeGate.TestsNotRunRule, AutoMergeRules.PersonHold(decision)?.RuleId);
    }

    [Fact]
    public async Task A_class_that_ran_and_passed_on_the_base_is_rejected_with_a_filter_too()
    {
        var (outcomes, findings, warnings) = await JudgeAsync(Filtered, ["NoopTests"]);

        Assert.Equal([nameof(BaseTestOutcome.PassesOnBase)], outcomes);
        Assert.Single(findings);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("dotnet test --filter 'Category!=E2E'")]
    [InlineData("dotnet test --filter \"Category!=\\\"E2E\\\"\"")]
    public async Task A_filter_that_cannot_be_read_makes_the_base_run_not_possible(string testCommand)
    {
        var (outcomes, findings, warnings) = await JudgeAsync(testCommand, ["NewE2ETests"], "NewE2ETests");

        Assert.Equal(["no run"], outcomes);
        Assert.Empty(findings);
        Assert.Contains("base run was not possible", Assert.Single(warnings).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_filter_that_leaves_no_room_for_a_class_makes_the_base_run_not_possible()
    {
        var (outcomes, _, _) = await JudgeAsync($"dotnet test --filter Name!={new string('n', CommandLineLimit.MaxCommandLength - 60)}", ["FixTests"], "FixTests");

        Assert.Equal(["no run"], outcomes);
    }

    [Fact]
    public void The_report_says_that_a_class_was_left_out_not_that_it_proves_the_fix()
    {
        var input = new GateInput([], new TestFacts(true, true, 1, 1, 0, "log", TestCountsKnown: true)
        {
            NewTestsOnBase = [new BaseTestResult("NewE2ETests", "tests/NewE2ETests.cs", BaseTestOutcome.NotRunOnBase)],
        }, new Evidence("001", null, null, null));

        Assert.Contains("| `NewE2ETests` | `tests/NewE2ETests.cs` | not run on base (the test filter leaves it out) |",
            GateReport.Create(input, new GateDecision(GateOutcome.Passed, []), new AutopilotConfig()).FactsTable(), StringComparison.Ordinal);
    }
}
