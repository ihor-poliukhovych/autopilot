using Autopilot.Core.Facts;
using Autopilot.Core.Gate;

namespace Autopilot.Core.Tests.Facts;

/// <summary>What a stored run of a base tree covers of a later plan (ADR 0281): when that is not certain, it does not.</summary>
public sealed class BaseCoverageTests
{
    private const string Project = "tests/A.Tests/A.Tests.csproj";

    private static TestPlan Plan(string? filter = null, bool e2e = false, string project = Project) => new(true, [project], "affected")
    {
        TestFilters = filter is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [project] = filter },
        UnfilteredTestProjects = e2e ? [project] : [],
    };

    private static CachedRun Part(string? filter = null, bool e2e = false, string project = Project, string command = "dotnet test \"A.slnx\"") =>
        BaseCoverage.PartsOf(command, Plan(filter, e2e, project)).Single();

    /// <summary>A stored run of the tests a real xunit report names: one of them has a display name of its own.</summary>
    private static StoredRun Run(CachedRun part, string project = Project)
    {
        var file = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        File.WriteAllText(file, """
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testId="1" testName="N.Outer.Slow" outcome="Passed" />
                <UnitTestResult testId="2" testName="does a thing" outcome="Failed" />
                <UnitTestResult testId="3" testName="N.Outer.Th(x: 1, s: &quot;a.b(c)&quot;)" outcome="Passed" />
                <UnitTestResult testId="3" testName="N.Outer.Th(x: 2, s: &quot;d&quot;)" outcome="Passed" />
                <UnitTestResult testId="4" testName="N.Outer+Inner.Deep" outcome="NotExecuted" />
              </Results>
              <TestDefinitions>
                <UnitTest name="N.Outer.Slow" id="1"><TestMethod codeBase="/r/A.Tests.dll" adapterTypeName="executor://xunit/VsTestRunner3/netcore/" className="N.Outer" name="Slow" /></UnitTest>
                <UnitTest name="does a thing" id="2"><TestMethod codeBase="/r/A.Tests.dll" adapterTypeName="executor://xunit/VsTestRunner3/netcore/" className="N.Outer" name="Named" /></UnitTest>
                <UnitTest name="N.Outer.Th(x: 1, s: &quot;a.b(c)&quot;)" id="3"><TestMethod codeBase="/r/A.Tests.dll" adapterTypeName="executor://xunit/VsTestRunner3/netcore/" className="N.Outer" name="Th" /></UnitTest>
                <UnitTest name="N.Outer+Inner.Deep" id="4"><TestMethod codeBase="/r/A.Tests.dll" adapterTypeName="executor://xunit/VsTestRunner3/netcore/" className="N.Outer+Inner" name="Deep" /></UnitTest>
              </TestDefinitions>
              <ResultSummary outcome="Failed"><Counters total="5" executed="4" passed="3" failed="1" notExecuted="1" /></ResultSummary>
            </TestRun>
            """);
        var counts = TrxTestCounts.ReadFile(file);
        File.Delete(file);
        return new StoredRun(part, false, 1, counts.Total, counts.Skipped, counts.Failed, DateTimeOffset.UnixEpoch)
        {
            TestNames = counts.Names,
            FailedNames = counts.FailedNames,
            Tests = [.. counts.Tests!.Select(t => t with { Project = project })],
        };
    }

    [Fact]
    public void A_run_of_a_whole_project_serves_a_filter_on_the_fully_qualified_name()
    {
        var named = BaseCoverage.Cover(Run(Part()), Part("FullyQualifiedName=n.outer.named|FullyQualifiedName~Outer+Inner."))!;

        // The display name does not matter: vstest matches the class and method.
        Assert.Equal(["N.Outer+Inner.Deep", "N.Outer.does a thing"], named.TestNames!);
        Assert.Equal((2, 1, 1), (named.Total, named.Skipped, named.Failed));
        Assert.False(named.TestsSucceeded);
        Assert.Equal(["N.Outer.does a thing"], named.FailedNames!);

        var theory = BaseCoverage.Cover(Run(Part()), Part("FullyQualifiedName~.Th"))!;
        Assert.Equal((2, 0), (theory.Total, theory.Failed));
        Assert.Empty(theory.FailedNames!);
        Assert.True(theory.TestsSucceeded);
    }

    [Theory]
    [InlineData("FullyQualifiedName~Nothing")]
    [InlineData("FullyQualifiedName~does")]
    [InlineData("Category!=E2E")]
    [InlineData("TestCategory=E2E")]
    [InlineData("Name~Slow")]
    [InlineData("DisplayName~thing")]
    [InlineData("Slow")]
    [InlineData("FullyQualifiedName~Slow&Category=E2E")]
    [InlineData("FullyQualifiedName ~ Slow")]
    [InlineData("FullyQualifiedName~Slow%2CTh")]
    [InlineData("(FullyQualifiedName~Slow")]
    [InlineData("FullyQualifiedName~Slow)")]
    public void A_filter_that_selects_nothing_or_that_stored_names_cannot_answer_is_not_covered(string filter) =>
        Assert.Null(BaseCoverage.Cover(Run(Part()), Part(filter)));

    [Theory]
    [InlineData("FullyQualifiedName!~Outer.", 1)]
    [InlineData("FullyQualifiedName!=N.Outer.Slow", 4)]
    [InlineData("(FullyQualifiedName~Slow|FullyQualifiedName~Th)&FullyQualifiedName!~Slow", 2)]
    public void The_operators_are_those_of_vstest(string filter, int total) =>
        Assert.Equal(total, BaseCoverage.Cover(Run(Part()), Part(filter))!.Total);

    [Fact]
    public void End_to_end_classes_in_a_run_and_in_a_plan_must_match()
    {
        Assert.Equal(new CachedRun(Project, null, false), Part());
        Assert.Equal(new CachedRun(Project, null, true), Part(e2e: true));
        Assert.Null(BaseCoverage.Cover(Run(Part(e2e: true)), Part()));
        Assert.Null(BaseCoverage.Cover(Run(Part()), Part(e2e: true)));
        Assert.Null(BaseCoverage.Cover(Run(Part(e2e: true)), Part("FullyQualifiedName~Slow")));
        Assert.NotNull(BaseCoverage.Cover(Run(Part(e2e: true)), Part("FullyQualifiedName~Slow", e2e: true)));
    }

    [Fact]
    public void An_equal_part_is_served_as_stored_also_without_a_test_list_and_no_other_part_is()
    {
        var run = Run(Part("Category=Slow")) with { Tests = null };

        Assert.Same(run, BaseCoverage.Cover(run, Part("Category=Slow")));
        Assert.Null(BaseCoverage.Cover(run, Part("Category=Fast")));
        Assert.Null(BaseCoverage.Cover(run, Part()));
        // A filtered run serves no other filter, also a narrower one.
        Assert.Null(BaseCoverage.Cover(Run(Part("FullyQualifiedName~Outer")), Part("FullyQualifiedName~Slow")));
    }

    [Fact]
    public void Projects_are_told_apart_by_their_path()
    {
        const string other = "examples/A.Tests/A.Tests.csproj";

        Assert.Null(BaseCoverage.Cover(Run(Part()), Part(project: other)));
        Assert.Null(BaseCoverage.Cover(Run(BaseCoverage.PartsOf("dotnet test", null).Single()), Part(e2e: true, project: other)));
    }

    [Fact]
    public void The_whole_command_is_served_only_by_a_run_of_it()
    {
        var whole = BaseCoverage.PartsOf("dotnet test", null).Single();

        Assert.Equal(new CachedRun(BaseCoverage.WholeCommand, null, true), whole);
        Assert.Null(BaseCoverage.Cover(Run(Part(e2e: true)), whole));
        Assert.NotNull(BaseCoverage.Cover(Run(whole) with { Part = whole }, Part(e2e: true)));
        Assert.Null(BaseCoverage.Cover(Run(whole), Part()));
    }

    [Theory]
    [InlineData("--filter \"Category!=E2E\"")]
    [InlineData("--filter=Category!=E2E")]
    [InlineData("--filter:\"Category!=E2E\"")]
    public void A_command_that_leaves_the_end_to_end_classes_out_does_so_in_every_part(string option)
    {
        var command = $"dotnet test \"A.slnx\" {option}";

        Assert.False(BaseCoverage.PartsOf(command, null).Single().IncludesE2E);
        Assert.False(Part(e2e: true, command: command).IncludesE2E);
        // The affected command and the rerun of failed tests keep one filter option.
        Assert.Single(TrxTestCounts.FilterValues(GateFactsCollector.AffectedTestCommand(command, Project)));
        Assert.Equal(["FullyQualifiedName~N.A"], TrxTestCounts.FilterValues(TrxTestCounts.RetryCommand(command, ["N.A"])!));
        Assert.Equal(["(Category!=E2E)&(FullyQualifiedName~X)"], TrxTestCounts.FilterValues(GateFactsCollector.AffectedTestCommand(command, Project, classFilter: "FullyQualifiedName~X")));
    }
}
