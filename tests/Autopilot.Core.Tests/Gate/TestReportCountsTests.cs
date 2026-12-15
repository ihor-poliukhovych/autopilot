using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;

namespace Autopilot.Core.Tests.Gate;

public sealed class TestReportCountsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "autopilot-report-" + Guid.NewGuid().ToString("N"));

    public TestReportCountsTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private TrxCounts Read(TestReportConfig? report = null) =>
        TestReportCounts.Read(_root, report ?? new TestReportConfig(), DateTime.UtcNow.AddMinutes(-5));

    private const string Junit =
        "<testsuites><testsuite name=\"a\"><testcase name=\"1\"/><testcase name=\"2\"><failure message=\"x\"/></testcase>" +
        "<testcase name=\"3\"><skipped/></testcase><testcase name=\"4\"><error message=\"e\"/></testcase></testsuite></testsuites>";

    private const string Jest =
        "{\"numTotalTests\":7,\"numPassedTests\":3,\"numFailedTests\":2,\"numPendingTests\":1,\"numTodoTests\":1,\"success\":false}";

    private const string Trx =
        "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><ResultSummary><Counters total=\"5\" failed=\"1\" error=\"0\" notExecuted=\"2\"/></ResultSummary></TestRun>";

    [Fact]
    public void Tests_are_counted_per_project_from_the_project_field_or_the_report_folder()
    {
        Write("junit-a.xml", "<testsuites project=\"app-a\"><testsuite><testcase name=\"1\"/><testcase name=\"2\"/></testsuite></testsuites>");
        Write("libs/b/junit.xml", "<testsuites><testsuite><testcase name=\"1\"/></testsuite></testsuites>");
        Write("test-results/apps/c/junit.xml", "<testsuites><testsuite><testcase name=\"1\"/><testcase name=\"2\"/><testcase name=\"3\"/></testsuite></testsuites>");
        Write("apps/c/jest-results.json", "{\"numTotalTests\":4}");

        var counts = Read();

        Assert.Equal(10, counts.Total);
        Assert.Equal(new Dictionary<string, int> { ["app-a"] = 2, ["apps/c"] = 7, ["libs/b"] = 1 }, counts.ProjectTotals);
    }

    [Theory]
    [InlineData("junit.xml")]
    [InlineData("reports/junit.xml")]
    [InlineData("test-results/junit.xml")]
    public void A_report_that_names_no_project_leaves_the_projects_of_the_run_unknown(string report)
    {
        Write("libs/b/junit.xml", "<testsuites><testsuite><testcase name=\"1\"/></testsuite></testsuites>");
        Write(report, "<testsuites><testsuite><testcase name=\"1\"/></testsuite></testsuites>");

        var counts = Read();

        Assert.Equal(2, counts.Total);
        Assert.Null(counts.ProjectTotals);
    }

    [Fact]
    public void Config_defaults_to_auto_detect_and_loads_from_json()
    {
        var defaults = new GateConfig().TestReport;
        Assert.Equal("auto", defaults.Kind);
        Assert.Equal(string.Empty, defaults.Path);

        var config = JsonSerializer.Deserialize<AutopilotConfig>(
            "{\"gate\":{\"testReport\":{\"kind\":\"junit\",\"path\":\"out/*.xml\"}}}", new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("junit", config!.Gate.TestReport.Kind);
        Assert.Equal("out/*.xml", config.Gate.TestReport.Path);

        Assert.Contains(ConfigLoader.Validate(new AutopilotConfig { Gate = new GateConfig { TestReport = new TestReportConfig { Kind = "nunit" } } }),
            p => p.Contains("gate.testReport.kind", StringComparison.Ordinal));
        Assert.DoesNotContain(ConfigLoader.Validate(new AutopilotConfig { Gate = new GateConfig { TestReport = new TestReportConfig { Kind = "jest-json" } } }),
            p => p.Contains("gate.testReport", StringComparison.Ordinal));
    }

    [Fact]
    public void Jest_reports_of_every_nx_project_are_summed_and_stale_or_dependency_reports_are_ignored()
    {
        const string Report = "{\"numTotalTests\":%N%,\"numFailedTests\":0,\"numPendingTests\":0,\"testResults\":[]}";
        Write("apps/web/jest-results.json", Report.Replace("%N%", "5"));
        Write("libs/ui/jest-results.json", Report.Replace("%N%", "7"));
        Write("apps/old/jest-results.json", Report.Replace("%N%", "100"));
        Write("node_modules/pkg/jest-results.json", Report.Replace("%N%", "1000"));
        var report = new TestReportConfig { Path = "**/jest-results.json" };
        var before = TestReportCounts.Snapshot(_root, report);
        Write("apps/web/jest-results.json", Report.Replace("%N%", "60")); // rewritten by the run
        Write("libs/ui/jest-results.json", Report.Replace("%N%", "70"));

        var counts = TestReportCounts.Read(_root, report, before);

        Assert.Equal(2, counts.Files);
        Assert.Equal(130, counts.Total);
    }

    [Fact]
    public void Junit_xml_is_read_into_total_skipped_and_failed()
    {
        Write("junit.xml", Junit);

        var counts = Read(new TestReportConfig { Kind = "junit" });

        Assert.Equal(new TrxCounts(1, 4, 1, 2), counts);
    }

    [Fact]
    public void Jest_json_names_and_statuses_of_the_tests_are_read_without_becoming_test_names()
    {
        Write("jest-results.json", "{\"numTotalTests\":2,\"numFailedTests\":1,\"testResults\":[{\"assertionResults\":[" +
            "{\"fullName\":\"Foo says it\",\"title\":\"says it\",\"status\":\"passed\"}," +
            "{\"fullName\":\"Foo breaks\",\"title\":\"breaks\",\"status\":\"failed\"},{\"title\":\"later\",\"status\":\"pending\"}]}]}");

        var counts = Read();

        Assert.Equal([new ReportedTest("Foo says it", "says it", false), new ReportedTest("Foo breaks", "breaks", true)], counts.Reported);
        Assert.Null(counts.Names);
    }

    [Fact]
    public void Jest_json_is_read_into_total_skipped_and_failed()
    {
        Write("reports/jest.json", Jest);

        var counts = Read(new TestReportConfig { Kind = "jest-json", Path = "reports/jest.json" });

        Assert.Equal(new TrxCounts(1, 7, 2, 2), counts);
    }

    [Fact]
    public void Vitest_json_is_read_and_accepted_by_config_validation()
    {
        Assert.DoesNotContain(ConfigLoader.Validate(new AutopilotConfig { Gate = new GateConfig { TestReport = new TestReportConfig { Kind = "vitest-json" } } }),
            p => p.Contains("gate.testReport", StringComparison.Ordinal));
        Write("reports/vitest.json", Jest);

        var counts = Read(new TestReportConfig { Kind = "vitest-json", Path = "reports/vitest.json" });

        Assert.Equal(new TrxCounts(1, 7, 2, 2), counts);
    }

    [Fact]
    public void Trx_is_read_through_the_reader()
    {
        Write("TestResults/run.trx", Trx);

        Assert.Equal(new TrxCounts(1, 5, 2, 1), Read(new TestReportConfig { Kind = "trx" }));
    }

    [Fact]
    public void Auto_picks_the_format_from_the_files_found()
    {
        Write("junit.xml", Junit);
        Assert.Equal(4, Read().Total);
        File.Delete(Path.Combine(_root, "junit.xml"));

        Write("test-results.json", Jest);
        Assert.Equal(7, Read().Total);
        File.Delete(Path.Combine(_root, "test-results.json"));

        Write("custom/out.trx", Trx);
        Assert.Equal(5, Read(new TestReportConfig { Path = "custom/*.trx" }).Total);
    }

    [Fact]
    public void Auto_with_a_path_picks_junit_or_jest_by_content()
    {
        Write("a/report.xml", Junit);
        Write("a/report.json", Jest);

        var counts = Read(new TestReportConfig { Path = "a/*" });

        Assert.Equal(new TrxCounts(2, 11, 3, 4), counts);
    }

    [Fact]
    public void No_report_leaves_the_counts_unknown()
    {
        Write("notes.txt", "Tests: 3 passed");
        Write("package.json", "{\"name\":\"app\"}");
        Write("node_modules/x/junit.xml", Junit);

        Assert.False(Read().Found);
    }

    [Fact]
    public void Unrelated_json_matched_by_a_default_pattern_is_ignored()
    {
        Write("report.json", "{\"hello\":1}");

        Assert.False(Read().Found);
    }

    [Fact]
    public void Broken_report_at_an_explicit_path_throws_so_the_counts_stay_unknown()
    {
        Write("r.json", "not json");

        Assert.Throws<InvalidDataException>(() => Read(new TestReportConfig { Kind = "jest-json", Path = "r.json" }));
    }

    [Fact]
    public void Old_files_are_ignored()
    {
        Write("junit.xml", Junit);
        File.SetLastWriteTimeUtc(Path.Combine(_root, "junit.xml"), DateTime.UtcNow.AddDays(-1));

        Assert.False(Read().Found);
    }
}
