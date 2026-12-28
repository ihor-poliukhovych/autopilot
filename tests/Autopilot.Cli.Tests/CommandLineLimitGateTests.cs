using System.Text.RegularExpressions;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Process;

namespace Autopilot.Cli.Tests;

/// <summary>Issue 973: no command of the gate is longer than a command line may be.</summary>
public sealed class CommandLineLimitGateTests
{
    private static readonly Evidence NoEvidence = new("001", null, null, null);

    private static readonly string[] ManyClasses = [.. Enumerable.Range(0, 150).Select(i => $"Feature{i:D3}".PadRight(60, 'x') + "Tests")];

    /// <summary>Runs no process: writes the TRX file each test command asks for, with the classes its filter names.</summary>
    private sealed class FakeLauncher : IProcessLauncher
    {
        public List<string> BaseTestRuns { get; } = [];

        public string? FailingClass { get; init; }

        /// <summary>Whether the shell refuses the branch's test command.</summary>
        public bool RefusesHead { get; init; }

        /// <summary>The number (from 1) of the filtered base run that crashes without a result.</summary>
        public int CrashingBaseRun { get; init; }

        /// <summary>Whether that run times out instead of crashing.</summary>
        public bool TimesOut { get; init; }

        public Task<ProcessResult> RunShellAsync(ShellLaunch launch, CancellationToken ct)
        {
            var command = launch.CommandLine;
            if (!command.StartsWith("dotnet test", StringComparison.Ordinal))
            {
                return Result(0, "built");
            }

            if (RefusesHead && launch.WorkingDirectory.Contains("@gate-head", StringComparison.Ordinal))
            {
                return Result(1, CommandLineLimit.Refusal + Environment.NewLine);
            }

            var tests = new List<(string Name, string Outcome)> { ("Demo.Tests.Old.Works", "Passed") };
            if (command.Contains("--filter", StringComparison.Ordinal))
            {
                BaseTestRuns.Add(command);
                if (BaseTestRuns.Count == CrashingBaseRun)
                {
                    return TimesOut ? Task.FromResult(new ProcessResult(-1, "late", string.Empty, "late", true, TimeSpan.Zero)) : Result(1, "crash");
                }

                tests = [.. Classes(command).Select(c => ($"Demo.Tests.{c}.Works", c == FailingClass ? "Failed" : "Passed"))];
            }

            var folder = Regex.Match(command, "--results-directory \"([^\"]+)\"").Groups[1].Value;
            Directory.CreateDirectory(folder);
            var failed = tests.Count(t => t.Outcome == "Failed");
            File.WriteAllText(Path.Combine(folder, "result.trx"), $"""
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <ResultSummary><Counters total="{tests.Count}" failed="{failed}" notExecuted="0" /></ResultSummary>
                  <Results>{string.Concat(tests.Select(t => $"<UnitTestResult testName=\"{t.Name}\" outcome=\"{t.Outcome}\" />"))}</Results>
                </TestRun>
                """);
            return Result(failed > 0 ? 1 : 0, "ran");
        }

        public static IEnumerable<string> Classes(string command) =>
            Regex.Matches(command, @"FullyQualifiedName~Demo\.Tests\.(\w+)\.").Select(m => m.Groups[1].Value);

        private static Task<ProcessResult> Result(int exitCode, string output) =>
            Task.FromResult(new ProcessResult(exitCode, output, string.Empty, output, false, TimeSpan.Zero));
    }

    private static async Task<GateInput> CollectAsync(FakeLauncher launcher)
    {
        using var repo = await TestRepo.CreateAsync();
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("tests/Demo.Tests/ManyTests.cs",
            "namespace Demo.Tests;\n" + string.Concat(ManyClasses.Select(c => $"public class {c} {{ [Fact] public void Works() {{ }} }}\n")));
        var head = (await repo.Git.CommitAllAsync(repo.Root, "add tests"))!;
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "build", Test = "dotnet test" } };
        return await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { Launcher = launcher }
            .CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);
    }

    [Fact]
    public async Task The_new_tests_run_on_the_base_in_several_commands_and_each_class_keeps_its_own_verdict()
    {
        var launcher = new FakeLauncher { FailingClass = ManyClasses[^1] };

        var input = await CollectAsync(launcher);

        Assert.True(launcher.BaseTestRuns.Count > 1, input.Tests.Log);
        Assert.All(launcher.BaseTestRuns, c => Assert.True(c.Length <= 8191, $"{c.Length} characters"));
        Assert.Equal(ManyClasses, launcher.BaseTestRuns.SelectMany(FakeLauncher.Classes));
        var result = input.Tests.NewTestsOnBase;
        Assert.NotNull(result);
        Assert.Equal(ManyClasses.Length, result.Count);
        Assert.Equal(ManyClasses[^1], Assert.Single(result, r => r.Outcome == BaseTestOutcome.FailsOnBase).ClassName);
    }

    [Fact]
    public async Task A_base_command_without_a_result_and_no_failure_elsewhere_makes_the_base_run_not_possible()
    {
        var launcher = new FakeLauncher { CrashingBaseRun = 2 };

        var input = await CollectAsync(launcher);

        Assert.True(launcher.BaseTestRuns.Count > 1, input.Tests.Log);
        Assert.Null(input.Tests.NewTestsOnBase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_small_base_run_that_crashes_or_times_out_in_the_extra_slot_is_run_again_in_the_normal_queue_and_only_the_rerun_counts(bool timesOut)
    {
        using var repo = await TestRepo.CreateAsync();
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("tests/Demo.Tests/SmallTests.cs", "namespace Demo.Tests;\npublic class SmallTests { [Fact] public void Works() { } }\n");
        var head = (await repo.Git.CommitAllAsync(repo.Root, "add test"))!;
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "build", Test = "dotnet test" } };
        var launcher = new FakeLauncher { CrashingBaseRun = 1, TimesOut = timesOut, FailingClass = "SmallTests" };
        var lines = new List<string>();
        using var scope = GateProgress.Begin(new GateProgress(lines.Add, _ => { }));

        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { Launcher = launcher }
            .CollectAsync("001", baseCommit, head, NoEvidence, CancellationToken.None);

        Assert.Equal(2, launcher.BaseTestRuns.Count);
        Assert.Equal(BaseTestOutcome.FailsOnBase, Assert.Single(input.Tests.NewTestsOnBase!).Outcome);
        Assert.Contains(lines, l => l.Contains("gate-basetests test slot: extra, waited", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("gate-basetests test slot: normal, waited", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refused_command_is_named_as_the_cause_instead_of_a_failed_test()
    {
        var input = await CollectAsync(new FakeLauncher { RefusesHead = true });

        Assert.True(input.Tests.CommandTooLong, input.Tests.Log);
        var finding = Assert.Single(MergeGate.Evaluate(input, new AutopilotConfig()).Findings, f => f.RuleId == "tests.pass");
        Assert.Contains("the command line is too long", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_filter_that_does_not_fit_beside_the_rest_of_the_command_is_left_off_and_the_other_parts_stay()
    {
        const string Project = "tests/LibTests/LibTests.csproj";
        var classes = Enumerable.Range(0, 60).Select(i => $"Lib{i:D2}".PadRight(60, 'x') + "Tests").ToList();
        var files = classes.ToDictionary(c => $"tests/LibTests/{c}.cs", c => $"namespace LibTests; public class {c} {{ [Fact] public void A() {{ new Thing(); }} }}\n");
        files["src/Lib/Lib.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\" />";
        files["src/Lib/Thing.cs"] = "class Thing {}\n";
        files[Project] = "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"1\" /><ProjectReference Include=\"../../src/Lib/Lib.csproj\" /></ItemGroup></Project>";
        using var repo = await TestRepo.CreateAsync(files);
        FileChange[] changes = [new("src/Lib/Thing.cs", FileChangeKind.Modified, 1, 0)];
        TestPlan Plan(string command) => new GateFactsCollector(repo.Git,
            new AutopilotConfig { Commands = new CommandsConfig { Build = "dotnet build", Test = command }, Gate = new GateConfig { Scope = "ci" } },
            repo.WorktreeRoot).PlanForCheck(repo.Root, changes);

        Assert.True(Plan("dotnet test").TestFilters.ContainsKey(Project));

        var configured = $"dotnet test --filter \"Name!={new string('n', 3000)}\"";
        var plan = Plan(configured);

        Assert.Equal([Project], plan.TestProjects);
        Assert.Empty(plan.TestFilters);
        Assert.Contains($"all tests run in {Project}: the filter is too long for a command line", plan.Description, StringComparison.Ordinal);
        Assert.Contains($"--filter \"(Name!={new string('n', 3000)})&Category!=E2E\"", GateFactsCollector.AffectedTestCommand(configured, Project), StringComparison.Ordinal);
    }

    [Fact]
    public void No_rerun_command_is_made_for_names_that_do_not_fit_a_command_line()
    {
        var names = ManyClasses.Select(c => $"Demo.Tests.{c}.Works").ToList();

        Assert.NotNull(TrxTestCounts.RetryCommand("dotnet test", names.Take(5).ToList()));
        Assert.Null(TrxTestCounts.RetryCommand("dotnet test", names));
    }
}
