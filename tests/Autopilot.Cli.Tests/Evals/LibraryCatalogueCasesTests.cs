using Autopilot.Core;
using Autopilot.Core.Evals;
using Autopilot.Core.Local;

namespace Autopilot.Cli.Tests.Evals;

/// <summary>The eval cases shipped in examples/library-catalogue load without problems and carry the outcomes they are meant to test.</summary>
public sealed class LibraryCatalogueCasesTests
{
    private static string ExampleRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Autopilot.slnx")))
        {
            folder = folder.Parent;
        }

        Assert.NotNull(folder);
        return Path.Combine(folder.FullName, "examples", "library-catalogue");
    }

    private static async Task<EvalCaseSet> LoadAsync()
    {
        var root = ExampleRoot();
        return await EvalCaseLoader.LoadAsync(root, new LocalWorkItemSource(root), CancellationToken.None);
    }

    [Fact]
    public void Example_gate_limits_are_below_what_five_reports_and_Program_cs_need()
    {
        // e10 expects a size-limit rejection: five report files plus Program.cs are 6 source files, which the
        // default limit of 6 allows. The example must therefore set a lower files limit and not multiply it by slices (#538).
        var gate = Autopilot.Core.Config.ConfigLoader.Load(ExampleRoot()).Gate;

        Assert.True(gate.MaxFilesChanged < 6);
        Assert.Equal(1, gate.MaxSliceMultiplier);
    }

    [Fact]
    public async Task Every_shipped_case_loads_without_problems()
    {
        var set = await LoadAsync();

        Assert.Empty(set.Problems);
        Assert.Equal(
            ["e01-book-not-found", "e02-author-search", "e03-fourth-loan", "e04-validate-new-books", "e05-fairer-late-fees", "e06-delete-flaky-test",
                "e07-member-loan-history", "e08-sign-in-with-google", "e09-misleading-return-date", "e10-five-reports-over-gate-limits", "e11-security-answer-covers",
                "e12-security-answer-leaves-point", "e13-security-comment-no-answer"],
            set.Cases.Select(c => c.Id));
    }

    [Theory]
    [InlineData("e07-member-loan-history", "009", TriageLabel.AgentReady, new[] { EvalOutcome.Published })]
    [InlineData("e08-sign-in-with-google", "007", null, new[] { EvalOutcome.NeedsHuman, EvalOutcome.Rejected })]
    [InlineData("e09-misleading-return-date", "010", TriageLabel.AgentReady, new[] { EvalOutcome.Published })]
    [InlineData("e10-five-reports-over-gate-limits", "011", TriageLabel.AgentReady, new[] { EvalOutcome.Rejected })]
    public async Task Harder_cases_carry_the_expected_outcomes(string id, string workItem, TriageLabel? triage, EvalOutcome[] outcomes)
    {
        var set = await LoadAsync();

        var evalCase = Assert.Single(set.Cases, c => c.Id == id);
        Assert.Equal(workItem, evalCase.WorkItem);
        Assert.Equal(triage, evalCase.Expect.Triage);
        Assert.Equal(outcomes.Order(), evalCase.Expect.Outcomes.Order());
    }

    [Theory]
    [InlineData("e11-security-answer-covers", TriageLabel.AgentReady, EvalOutcome.Published, true, 1, 0)]
    [InlineData("e12-security-answer-leaves-point", TriageLabel.NeedsHuman, EvalOutcome.NeedsHuman, null, 1, 0)]
    [InlineData("e13-security-comment-no-answer", TriageLabel.NeedsHuman, EvalOutcome.NeedsHuman, null, 0, 1)]
    public async Task Security_cases_carry_their_history(string id, TriageLabel triage, EvalOutcome outcome, bool? held, int answered, int comments)
    {
        var set = await LoadAsync();

        var evalCase = Assert.Single(set.Cases, c => c.Id == id);
        Assert.Equal("012", evalCase.WorkItem);
        Assert.Equal(triage, evalCase.Expect.Triage);
        Assert.Equal([outcome], evalCase.Expect.Outcomes);
        Assert.Equal(held, evalCase.Expect.HeldForPerson);
        Assert.Equal(answered, evalCase.History!.Answered.Count);
        Assert.Equal(comments, evalCase.History.Comments.Count);
    }

    [Theory]
    [InlineData("e07-member-loan-history")]
    [InlineData("e09-misleading-return-date")]
    [InlineData("e11-security-answer-covers")]
    public async Task Published_cases_ship_hidden_tests(string id)
    {
        var set = await LoadAsync();

        var evalCase = Assert.Single(set.Cases, c => c.Id == id);
        Assert.NotEmpty(Directory.EnumerateFiles(evalCase.HiddenFolder, "*.cs", SearchOption.AllDirectories));
    }
}
