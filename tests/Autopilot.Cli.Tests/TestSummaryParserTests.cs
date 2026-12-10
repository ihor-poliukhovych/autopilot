using Autopilot.Core.Facts;

namespace Autopilot.Cli.Tests;

public sealed class TestSummaryParserTests
{
    [Fact]
    public void Sums_vstest_lines_over_projects_including_failed()
    {
        var output = """
            Build succeeded.
            Passed!  - Failed:     0, Passed:    12, Skipped:     1, Total:    13, Duration: 1 s - Library.Tests.dll (net10.0)
            Failed!  - Failed:     2, Passed:     3, Skipped:     0, Total:     5, Duration: 300 ms - Api.Tests.dll (net10.0)
            """;

        var summary = TestSummaryParser.Parse(output);

        Assert.True(summary.Found);
        Assert.Equal(18, summary.Total);
        Assert.Equal(2, summary.Failed);
        Assert.Equal(15, summary.Passed);
        Assert.Equal(1, summary.Skipped);
    }

    [Fact]
    public void Reads_testing_platform_summary()
    {
        var output = """
            Running tests from Library.Tests.dll
            Test summary: total: 13, failed: 0, succeeded: 12, skipped: 1, duration: 2.1s
            Test run succeeded.
            """;

        var summary = TestSummaryParser.Parse(output);

        Assert.True(summary.Found);
        Assert.Equal(13, summary.Total);
        Assert.Equal(0, summary.Failed);
        Assert.Equal(12, summary.Passed);
        Assert.Equal(1, summary.Skipped);
    }

    [Fact]
    public void Ignores_ansi_colour_codes()
    {
        var summary = TestSummaryParser.Parse("\u001b[32;1mPassed!\u001b[0m  - Failed: 0, Passed: 4, Skipped: 0, Total: 4");
        Assert.Equal(4, summary.Total);
    }

    [Fact]
    public void Returns_none_when_there_is_no_summary()
    {
        var summary = TestSummaryParser.Parse("error CS1002: ; expected");
        Assert.False(summary.Found);
        Assert.Equal(0, summary.Total);
    }

    [Theory]
    [InlineData("NX   No tasks were run")]
    [InlineData("NX   Successfully ran target test for 0 projects")]
    [InlineData("\u001b[32mNX\u001b[0m   No tasks were run")]
    public void Recognises_an_nx_run_with_nothing_to_test(string output)
    {
        var summary = TestSummaryParser.Parse(output);

        Assert.True(summary.Found);
        Assert.True(summary.EmptyRun);
        Assert.Equal(0, summary.Total);
    }

    [Fact]
    public void A_real_summary_wins_over_empty_run_wording()
    {
        var summary = TestSummaryParser.Parse("Passed!  - Failed: 0, Passed: 2, Skipped: 0, Total: 2\nNo tasks were run");
        Assert.False(summary.EmptyRun);
        Assert.Equal(2, summary.Total);
    }
}
