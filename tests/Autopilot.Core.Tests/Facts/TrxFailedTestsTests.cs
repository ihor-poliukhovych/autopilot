using Autopilot.Core.Facts;

namespace Autopilot.Core.Tests.Facts;

/// <summary>The gate runs the tests that failed once more, alone, before a failure counts.</summary>
public sealed class TrxFailedTestsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public TrxFailedTestsTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private void WriteTrx(string file, params (string Name, string Outcome)[] results)
    {
        var rows = string.Concat(results.Select(r => $"""<UnitTestResult testName="{r.Name}" outcome="{r.Outcome}" />"""));
        File.WriteAllText(Path.Combine(_folder, file), $"""
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>{rows}</Results>
              <ResultSummary outcome="Failed"><Counters total="{results.Length}" failed="1" /></ResultSummary>
            </TestRun>
            """);
    }

    [Fact]
    public void Failed_tests_are_read_from_every_trx_file_once_without_theory_arguments()
    {
        WriteTrx("a.trx", ("A.Tests.One.Slow", "Failed"), ("A.Tests.One.Fine", "Passed"), ("A.Tests.Two.Case(x: 1)", "Failed"));
        WriteTrx("b.trx", ("A.Tests.Two.Case(x: 2)", "Error"), ("B.Tests.Skip", "NotExecuted"));

        var failed = TrxTestCounts.FailedTests(_folder, DateTime.UtcNow.AddMinutes(-1));

        Assert.Equal(["A.Tests.One.Slow", "A.Tests.Two.Case"], failed);
    }

    [Fact]
    public void Failed_names_for_the_base_comparison_keep_theory_arguments_and_are_unknown_when_a_failure_is_not_named()
    {
        WriteTrx("a.trx", ("A.Tests.Two.Case(x: 1)", "Failed"), ("A.Tests.One.Fine", "Passed"));

        Assert.Equal(["A.Tests.Two.Case(x: 1)"], TrxTestCounts.Read(_folder, DateTime.MinValue).FailedNames!);

        // The counters of this file say one test failed, and no result names it.
        WriteTrx("b.trx", ("A.Tests.One.Other", "Passed"));
        Assert.Null(TrxTestCounts.Read(_folder, DateTime.MinValue).FailedNames);
    }

    [Fact]
    public void Trx_files_older_than_the_run_are_not_read()
    {
        WriteTrx("old.trx", ("A.Tests.One.Slow", "Failed"));
        File.SetLastWriteTimeUtc(Path.Combine(_folder, "old.trx"), DateTime.UtcNow.AddHours(-1));

        Assert.Empty(TrxTestCounts.FailedTests(_folder, DateTime.UtcNow.AddMinutes(-1)));
    }

    [Fact]
    public void The_retry_command_filters_on_the_failed_tests_only()
    {
        var command = TrxTestCounts.RetryCommand("dotnet test Autopilot.slnx", ["A.Tests.One.Slow", "A.Tests.Nested+Inner.Case"]);

        Assert.Equal("dotnet test Autopilot.slnx --filter \"FullyQualifiedName~A.Tests.One.Slow|FullyQualifiedName~A.Tests.Nested+Inner.Case\"", command);

        // The filter of an affected run (ADR 0165) is replaced, not doubled.
        Assert.Equal("dotnet test \"p.csproj\" --no-build --filter \"FullyQualifiedName~A.One\"",
            TrxTestCounts.RetryCommand("dotnet test \"p.csproj\" --filter \"Category!=E2E\" --no-build", ["A.One"]));
    }

    [Theory]
    [InlineData("A.Tests.\"quoted\"")]
    [InlineData("A.Tests.One & del")]
    [InlineData("")]
    public void No_retry_when_a_name_cannot_go_into_a_filter_safely(string name)
    {
        Assert.Null(TrxTestCounts.RetryCommand("dotnet test", [name]));
    }
}
