using System.Text;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;

namespace Autopilot.Core.Tests.Facts;

/// <summary>Task 1000: a test that fails on the branch in a file the change does not touch is rerun alone up to 3 times.</summary>
public class GateRerunTests
{
    private const string Flaky = "Autopilot.Core.Tests.DeltaAttemptTests.A_small_edit";
    private const string Untouched = "Autopilot.Core.Tests.ClockTests.Ticks";

    private static readonly string[] ChangedWebOnly = ["src/Autopilot.Web/wwwroot/app.js", "src/Autopilot.Web/wwwroot/settings.js"];

    // Each round passes the tests whose names the script lists for that round (1-based).
    private static Func<IReadOnlyList<string>, Task<RerunRound?>> Script(List<IReadOnlyList<string>> asked, params string[][] passing)
    {
        var round = 0;
        return tests =>
        {
            asked.Add(tests);
            var passed = round < passing.Length ? passing[round] : [];
            round++;
            return Task.FromResult<RerunRound?>(new RerunRound($"dotnet test --filter round{round}", passed.ToHashSet(StringComparer.Ordinal)));
        };
    }

    [Fact]
    public async Task A_test_in_an_untouched_file_that_passes_on_the_second_of_three_reruns_is_flaky_and_the_gate_does_not_reject()
    {
        var log = new StringBuilder();
        var asked = new List<IReadOnlyList<string>>();

        var outcome = await GateRerun.RunAsync("gate-head", [Flaky], ChangedWebOnly, GateRerun.MaxReruns, Script(asked, [], [Flaky]), log);

        Assert.True(outcome.Passed);
        Assert.Equal([Flaky], outcome.Flaky);
        Assert.Empty(outcome.Remaining);
        Assert.Equal(2, asked.Count); // it stops at the first pass: no third run

        // What the gate does with it: the branch run counts as passed, so nothing rejects.
        var facts = new TestFacts(true, outcome.Passed, 10, 10, 0, log.ToString()) { FlakyTests = outcome.Flaky };
        var input = new GateInput(
            [new("src/App/Service.cs", FileChangeKind.Modified, 10, 2), new("tests/App.Tests/ServiceTests.cs", FileChangeKind.Modified, 20, 0)],
            facts,
            new Evidence("1", new TriageResult(TriageLabel.AgentReady, "clear", ["works"], RiskLevel.Low),
                new SelfReview("did it", ["t"], []), new ReviewResult(ReviewVerdict.Approve, [])));
        var decision = MergeGate.Evaluate(input, new AutopilotConfig());
        Assert.True(decision.Outcome == GateOutcome.Passed, string.Join("; ", decision.Findings.Select(f => f.RuleId + ": " + f.Message)));
    }

    [Fact]
    public async Task The_gate_log_lists_each_rerun_of_a_failing_test_with_its_result()
    {
        var log = new StringBuilder();

        await GateRerun.RunAsync("gate-head", [Flaky], ChangedWebOnly, GateRerun.MaxReruns, Script([], [], [Flaky]), log);

        var text = log.ToString();
        Assert.Contains($"== gate-head: rerun 1 of 3: {Flaky}: failed", text, StringComparison.Ordinal);
        Assert.Contains($"== gate-head: rerun 2 of 3: {Flaky}: passed", text, StringComparison.Ordinal);
        Assert.DoesNotContain("rerun 3 of 3", text, StringComparison.Ordinal);
        Assert.Contains("running them once more alone: dotnet test --filter round1 (rerun 1 of 3)", text, StringComparison.Ordinal);
        Assert.Contains($"flaky, passed when run again alone: {Flaky}", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_test_that_fails_in_all_three_reruns_stands_as_a_failure()
    {
        var log = new StringBuilder();
        var asked = new List<IReadOnlyList<string>>();

        var outcome = await GateRerun.RunAsync("gate-head", [Flaky], ChangedWebOnly, GateRerun.MaxReruns, Script(asked), log);

        Assert.False(outcome.Passed);
        Assert.Empty(outcome.Flaky);
        Assert.Equal([Flaky], outcome.Remaining);
        Assert.Equal(3, asked.Count);
        Assert.Equal(3, log.ToString().Split('\n').Count(l => l.Contains($"{Flaky}: failed", StringComparison.Ordinal)));
        Assert.Contains("the failure stands", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_the_tests_still_failing_are_run_again_and_a_test_in_a_changed_file_is_never_rerun()
    {
        var log = new StringBuilder();
        var asked = new List<IReadOnlyList<string>>();
        var changed = new[] { "tests/Autopilot.Core.Tests/Facts/ClockTests.cs" };

        var outcome = await GateRerun.RunAsync("gate-head", [Flaky, Untouched], changed, GateRerun.MaxReruns, Script(asked, [Flaky]), log);

        // ClockTests.cs is part of the change: its test counts against the branch without a rerun.
        Assert.Equal([[Flaky]], asked);
        Assert.Equal([Flaky], outcome.Flaky);
        Assert.Equal([Untouched], outcome.Remaining);
        Assert.False(outcome.Passed);
        Assert.Contains($"{Untouched}: not rerun, its test file is part of the change", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_known_change_every_failed_test_is_run_again_once()
    {
        var asked = new List<IReadOnlyList<string>>();

        var outcome = await GateRerun.RunAsync("slice", [Flaky, Untouched], null, 1, Script(asked, [Flaky]), new StringBuilder());

        Assert.Single(asked);
        Assert.Equal([Flaky, Untouched], asked[0]);
        Assert.Equal([Untouched], outcome.Remaining);
    }

    [Fact]
    public async Task A_rerun_that_cannot_be_made_leaves_the_failure()
    {
        var outcome = await GateRerun.RunAsync("gate-head", [Flaky], ChangedWebOnly, 3, _ => Task.FromResult<RerunRound?>(null), new StringBuilder());

        Assert.Empty(outcome.Flaky);
        Assert.Equal([Flaky], outcome.Remaining);
    }

    [Theory]
    [InlineData("tests/Autopilot.Core.Tests/Pool/DeltaAttemptTests.cs", false)]
    [InlineData("src/Autopilot.Web/wwwroot/app.js", true)]
    [InlineData("docs/DeltaAttemptTests.md", false)]
    [InlineData("tests/Autopilot.Core.Tests/Pool/PoolOverlapModeTests.cs", true)]
    public void A_test_is_in_a_touched_file_when_a_changed_file_is_named_like_its_class(string changed, bool untouched) =>
        Assert.Equal(untouched, GateRerun.InUntouchedTestFile(Flaky, [changed]));
}
