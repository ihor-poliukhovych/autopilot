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

        /// <summary>NUnit and MSTest name a result by its method only; the class is in the test definition.</summary>
        public bool MethodOnly { get; init; }

        /// <summary>The name a test reports, such as an xUnit display name with a dot.</summary>
        public string? Display { get; init; }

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
            var leaf = Display ?? "Works";
            var results = named ? tests.Select(c => ($"{(MethodOnly || Display is not null ? string.Empty : $"Demo.Tests.{c}.")}{leaf}", failed.Contains(c) ? "Failed" : "Passed", c)) : [("Demo.Tests.Old.Works", "Passed", "Old")];
            var folder = FakeLauncher.ResultsFolder(command);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "result.trx"), $"""
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <ResultSummary><Counters total="{results.Count()}" failed="{failed.Count}" notExecuted="0" /></ResultSummary>
                  <TestDefinitions>{string.Concat(results.Select(t => $"<UnitTest id=\"{t.Item3}\"><TestMethod className=\"Demo.Tests.{t.Item3}\" /></UnitTest>"))}</TestDefinitions>
                  <Results>{string.Concat(results.Select(t => $"<UnitTestResult testId=\"{t.Item3}\" testName=\"{t.Item1}\" outcome=\"{t.Item2}\" />"))}</Results>
                </TestRun>
                """);
            return Task.FromResult(Ended(failed.Count > 0 ? 1 : 0));
        }

        private static ProcessResult Ended(int exitCode) => new(exitCode, "ran", string.Empty, "ran", false, TimeSpan.Zero);
    }

    private static Task<(List<string> Outcomes, List<GateFinding> Findings, List<GateFinding> Warnings)> JudgeAsync(string testCommand, string[] classes, params string[] failOnBase) =>
        JudgeAsync(testCommand, new Platform { FailOnBase = failOnBase }, classes);

    private static async Task<(List<string> Outcomes, List<GateFinding> Findings, List<GateFinding> Warnings)> JudgeAsync(string testCommand, Platform platform, string[] classes)
    {
        var (outcomes, decision) = await DecideAsync(testCommand, platform, classes);
        static List<GateFinding> Rule(IEnumerable<GateFinding> all) => [.. all.Where(f => f.RuleId == MergeGate.TestChangeRule)];
        return (outcomes, Rule(decision.Findings), Rule(decision.Warnings));
    }

    private static async Task<(List<string> Outcomes, GateDecision Decision)> DecideAsync(string testCommand, Platform platform, string[] classes)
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
        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { Launcher = platform }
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
        var (outcomes, decision) = await DecideAsync(Filtered, new Platform { FailOnBase = ["NewE2ETests"] }, ["NoopTests", "NewE2ETests"]);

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
    [InlineData(Filtered)]
    [InlineData("dotnet test")]
    public async Task A_class_named_by_method_only_is_read_by_its_class_on_the_base(string testCommand)
    {
        var platform = new Platform { FailOnBase = ["FixTests"], MethodOnly = true };
        var (outcomes, _, _) = await JudgeAsync(testCommand, platform, ["FixTests", "NoopTests"]);

        Assert.Equal([nameof(BaseTestOutcome.FailsOnBase), nameof(BaseTestOutcome.PassesOnBase)], outcomes);

        // A class that passes on the base is still refused when it is the only new one.
        var (alone, findings, _) = await JudgeAsync(testCommand, new Platform { MethodOnly = true }, ["NoopTests"]);
        Assert.Equal([nameof(BaseTestOutcome.PassesOnBase)], alone);
        Assert.Single(findings);
    }

    [Fact]
    public async Task A_test_with_a_dot_in_its_display_name_is_not_reported_as_left_out_by_the_filter()
    {
        var (outcomes, _, _) = await JudgeAsync(Filtered, new Platform { Display = "rounds 1.5 up" }, ["RoundTests"]);

        Assert.Equal([nameof(BaseTestOutcome.PassesOnBase)], outcomes);
    }

    [Fact]
    public async Task A_class_named_only_in_the_arguments_of_another_failing_test_does_not_fail_on_the_base()
    {
        var platform = new Platform { FailOnBase = ["FixTests"], Display = "Reads(path: x.NoopTests.cs)" };
        var (outcomes, _, _) = await JudgeAsync("dotnet test", platform, ["FixTests", "NoopTests"]);

        Assert.Equal([nameof(BaseTestOutcome.FailsOnBase), nameof(BaseTestOutcome.PassesOnBase)], outcomes);
    }

    [Fact]
    public async Task A_failing_test_with_the_display_name_v1_5_counts_for_its_own_class()
    {
        var (outcomes, _, _) = await JudgeAsync("dotnet test", new Platform { FailOnBase = ["FixTests"], Display = "v1.5" }, ["FixTests", "NoopTests"]);

        Assert.Equal([nameof(BaseTestOutcome.FailsOnBase), nameof(BaseTestOutcome.PassesOnBase)], outcomes);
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
