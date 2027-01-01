using System.Text.RegularExpressions;
using Autopilot.Core.Evals;

namespace Autopilot.Core.Tests;

/// <summary>
/// The eval case drafts in <c>docs/evals/drafts</c> (cases made from real tasks of this repository) load without a case
/// problem and keep the shape the docs promise. Whether a hidden test fails on the base commit and passes on the solution is
/// checked by <c>autopilot eval</c> itself, which needs the git history and runs the tests.
/// </summary>
public sealed partial class RepositoryEvalDraftsTests
{
    private static readonly string Drafts = Path.Combine(FindRoot(), "docs", "evals", "drafts");

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Autopilot.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException("Autopilot.slnx was not found above the test folder.");
    }

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex FullHash();

    private sealed class NoWorkItems : IWorkItemSource
    {
        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WorkItem>>([]);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult<WorkItem?>(null);

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;
    }

    private static async Task<(List<EvalCase> Cases, List<string> Problems)> LoadAsync()
    {
        var cases = new List<EvalCase>();
        var problems = new List<string>();
        foreach (var folder in Directory.EnumerateDirectories(Drafts).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(folder);
            var (evalCase, caseProblems) = await EvalCaseLoader.ParseAsync(
                name, folder, await File.ReadAllTextAsync(Path.Combine(folder, EvalCaseLoader.CaseFileName)), new NoWorkItems(), CancellationToken.None);
            problems.AddRange(caseProblems.Select(p => $"{name}: {p}"));
            if (evalCase is not null)
            {
                cases.Add(evalCase);
            }
        }

        return (cases, problems);
    }

    [Fact]
    public async Task The_drafts_load_without_a_case_problem_and_have_the_promised_shape()
    {
        var (cases, problems) = await LoadAsync();

        Assert.Empty(problems);
        Assert.InRange(cases.Count, 18, 22);
        Assert.Equal(cases.Count, cases.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.InRange(cases.Count(c => c.Split == EvalCaseLoader.HoldoutSplit), 6, 7);
        Assert.Single(cases, c => c.Description.Contains("TRAP", StringComparison.Ordinal));
        foreach (var c in cases)
        {
            Assert.Matches(FullHash(), c.BaseCommit ?? string.Empty);
            Assert.Matches(FullHash(), c.SolutionCommit ?? string.Empty);
            Assert.NotEqual(c.BaseCommit, c.SolutionCommit);
            Assert.False(string.IsNullOrWhiteSpace(c.Task?.Title), c.Id);
            Assert.False(string.IsNullOrWhiteSpace(c.Task?.Body), c.Id);
            Assert.True(Directory.EnumerateFiles(c.HiddenFolder, "*.cs", SearchOption.AllDirectories).Any(), c.Id);
        }
    }

    [Fact]
    public async Task The_index_names_every_case_and_says_which_went_wrong_and_which_was_accepted_at_once()
    {
        var (cases, _) = await LoadAsync();
        var index = await File.ReadAllTextAsync(Path.Combine(Drafts, "README.md"));

        foreach (var c in cases)
        {
            var row = index.Split('\n').SingleOrDefault(l => l.StartsWith($"| `{c.Id}` |", StringComparison.Ordinal));
            Assert.NotNull(row);
            Assert.True(row.Contains("went wrong", StringComparison.Ordinal) || row.Contains("accepted at once", StringComparison.Ordinal), c.Id);
            Assert.Equal(c.Split, row.Contains("holdout", StringComparison.Ordinal) ? EvalCaseLoader.HoldoutSplit : EvalCaseLoader.TuneSplit);
        }

        var wrong = index.Split('\n').Count(l => l.StartsWith("| `c", StringComparison.Ordinal) && l.Contains("went wrong", StringComparison.Ordinal));
        Assert.InRange(wrong, cases.Count * 2 / 5, (cases.Count * 3 / 5) + 1);
    }

    [Fact]
    public void No_draft_holds_the_name_of_another_project()
    {
        foreach (var file in Directory.EnumerateFiles(Drafts, "*", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("catalogue", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Catalogue.Api", text, StringComparison.Ordinal);
        }
    }
}
