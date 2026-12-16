using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;

namespace Autopilot.Core.Tests.Gate;

/// <summary>A tests.pass rejection names the failing tests and the first line of each message, so the retry can fix them (issue 665).</summary>
public sealed class FailedTestNamesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public FailedTestNamesTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private TrxCounts ReadReports() => TestReportCounts.Read(_root, new TestReportConfig(), DateTime.UtcNow.AddMinutes(-5));

    private static TestFacts Failing(IReadOnlyList<FailedTestDetail>? details, IReadOnlyList<string>? before = null, IReadOnlyList<string>? after = null) =>
        new(true, false, 10, 10, 0, "log") { FailedDetailsAfter = details, FailedTestsBefore = before, FailedTestsAfter = after };

    private static GateDecision Decide(TestFacts tests)
    {
        var evidence = new Evidence("42", new TriageResult(TriageLabel.AgentReady, "clear", ["works"], RiskLevel.Low),
            new SelfReview("did it", ["X.Works"], []), new ReviewResult(ReviewVerdict.Approve, []));
        return MergeGate.Evaluate(new GateInput([new FileChange("src/A.cs", FileChangeKind.Modified, 5, 1)], tests, evidence), new AutopilotConfig());
    }

    [Fact]
    public void A_failing_trx_gives_the_test_names_with_the_first_line_of_the_message()
    {
        Directory.CreateDirectory(Path.Combine(_root, "TestResults"));
        File.WriteAllText(Path.Combine(_root, "TestResults", "r.trx"), """
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testName="Docs.Tests.Section.AllowsFiveBullets" outcome="Failed">
                  <Output><ErrorInfo><Message>Expected 5 but found 6.
            second line</Message><StackTrace>at X</StackTrace></ErrorInfo></Output>
                </UnitTestResult>
                <UnitTestResult testName="Docs.Tests.Section.Fine" outcome="Passed" />
              </Results>
              <ResultSummary outcome="Failed"><Counters total="2" failed="1" /></ResultSummary>
            </TestRun>
            """);

        var details = ReadReports().FailedDetails;

        Assert.Equal([new FailedTestDetail("Docs.Tests.Section.AllowsFiveBullets", "Expected 5 but found 6.")], details);
        var finding = Assert.Single(Decide(Failing(details)).Findings, f => f.RuleId == "tests.pass");
        Assert.Contains("Docs.Tests.Section.AllowsFiveBullets (Expected 5 but found 6.)", finding.Message, StringComparison.Ordinal);
        Assert.EndsWith("See the gate log.", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_failing_junit_report_gives_the_test_names_with_the_message()
    {
        File.WriteAllText(Path.Combine(_root, "junit.xml"), """
            <testsuites><testsuite name="s" tests="2">
              <testcase classname="docs.Section" name="every bullet links a decision"><failure message="bullet 3 has no link">trace</failure></testcase>
              <testcase classname="docs.Section" name="ok" />
            </testsuite></testsuites>
            """);

        var details = ReadReports().FailedDetails;

        Assert.Equal([new FailedTestDetail("docs.Section.every bullet links a decision", "bullet 3 has no link")], details);
        var finding = Assert.Single(Decide(Failing(details)).Findings, f => f.RuleId == "tests.pass");
        Assert.Contains("docs.Section.every bullet links a decision (bullet 3 has no link)", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_failing_jest_report_gives_the_test_names_with_the_message()
    {
        File.WriteAllText(Path.Combine(_root, "jest-results.json"), """
            {"numTotalTests":2,"numFailedTests":1,"numPendingTests":0,"testResults":[{"assertionResults":[
              {"title":"adds","fullName":"calc adds","status":"failed","failureMessages":["Error: expected 3\n    at x"]},
              {"title":"subs","fullName":"calc subs","status":"passed","failureMessages":[]}]}]}
            """);

        Assert.Equal([new FailedTestDetail("calc adds", "Error: expected 3")], ReadReports().FailedDetails);
    }

    [Fact]
    public void At_most_ten_tests_are_named_and_the_rest_are_counted()
    {
        var details = Enumerable.Range(1, 13).Select(i => new FailedTestDetail($"T.Test{i:00}", $"boom {i}")).ToList();

        var message = Assert.Single(Decide(Failing(details)).Findings, f => f.RuleId == "tests.pass").Message;

        Assert.Contains("T.Test10 (boom 10)", message, StringComparison.Ordinal);
        Assert.DoesNotContain("T.Test11", message, StringComparison.Ordinal);
        Assert.Contains("and 3 more", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_readable_names_the_finding_keeps_its_short_text()
    {
        var message = Assert.Single(Decide(Failing(null)).Findings, f => f.RuleId == "tests.pass").Message;

        Assert.Equal("Tests failed on a clean checkout of the branch. See the gate log.", message);
    }

    [Fact]
    public void New_failures_next_to_failures_on_the_base_carry_their_messages()
    {
        var tests = Failing([new FailedTestDetail("A", "old"), new FailedTestDetail("C", "new break")], ["A"], ["A", "C"]);

        var message = Assert.Single(Decide(tests).Findings, f => f.RuleId == "tests.pass").Message;

        Assert.Contains("do not fail on the base: C (new break). See", message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_retry_and_the_master_get_the_names()
    {
        var tests = Failing([new FailedTestDetail("T.One", "bad value")]);
        var decision = Decide(tests);

        Assert.Contains("T.One (bad value)", AutopilotPipeline.RejectedMessage(decision, null), StringComparison.Ordinal);
        Assert.Contains("T.One (bad value)", GateFix.TestFailureOutput(tests, "tail"), StringComparison.Ordinal);
        Assert.EndsWith("tail", GateFix.TestFailureOutput(tests, "tail"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_gate_checks_file_keeps_the_names_and_its_readers_skip_the_line()
    {
        GateCheckLog.Add(_root, GateCheckLog.Tests, false, ["tests.pass"]);
        GateCheckLog.AddDetail(_root, GateCheckLog.Tests, "Tests failed: T.One (bad\nvalue)");

        Assert.Contains("Tests pass.detail=Tests failed: T.One (bad value)", File.ReadAllText(Path.Combine(_root, GateCheckLog.FileName)), StringComparison.Ordinal);
        var result = Assert.Single(GateCheckLog.Read(_root));
        Assert.False(result.Value.Passed);
        Assert.Equal(["tests.pass"], result.Value.FailedRules);
    }

    private const string TwoStepLog = "== gate-head: dotnet test\nHEAD OUTPUT: Migrations_count expected 4 but found 3\n-> exit code 1\n"
        + "== gate-head: 2 test(s) failed; running them once more alone: dotnet test --filter x (rerun 1 of 1)\nRERUN OUTPUT\n"
        + "== gate-head: the failed tests failed again: the failure stands: Db.Tests.Migrations_count, Db.Tests.Theory(1, 2).\n"
        + "== gate-basetests (abc): dotnet build\nBASE OUTPUT error CS1061\n-> exit code 1\n";

    [Fact]
    public void Without_details_the_finding_names_the_tests_the_gate_log_says_failed_again()
    {
        var tests = new TestFacts(true, false, 10, 10, 0, TwoStepLog);

        var message = Assert.Single(Decide(tests).Findings, f => f.RuleId == "tests.pass").Message;

        Assert.Contains("Db.Tests.Migrations_count, Db.Tests.Theory(1, 2)", message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_fix_round_text_names_the_tests_and_holds_the_head_output_not_the_base_tests_output()
    {
        var tests = new TestFacts(true, false, 10, 10, 0, TwoStepLog);

        var text = GateFix.TestFailureOutput(tests, AutopilotPipeline.TailOf(GateFix.HeadOutput(tests)));

        Assert.Contains("Db.Tests.Migrations_count", text, StringComparison.Ordinal);
        Assert.Contains("HEAD OUTPUT", text, StringComparison.Ordinal);
        Assert.DoesNotContain("BASE OUTPUT", text, StringComparison.Ordinal);
        Assert.DoesNotContain("CS1061", text, StringComparison.Ordinal);
    }
}
