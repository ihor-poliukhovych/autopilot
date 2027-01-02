using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Gate;
using Autopilot.Core.Paths;
using Autopilot.Core.Pool;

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
    public async Task The_index_names_every_case_and_says_which_went_wrong_which_was_accepted_at_once_and_which_is_not_known()
    {
        var (cases, _) = await LoadAsync();
        var index = await File.ReadAllTextAsync(Path.Combine(Drafts, "README.md"));

        foreach (var c in cases)
        {
            var row = index.Split('\n').SingleOrDefault(l => l.StartsWith($"| `{c.Id}` |", StringComparison.Ordinal));
            Assert.NotNull(row);
            Assert.Contains(row.Split('|')[3].Trim().Split(',')[0], new[] { "went wrong", "accepted at once", "not known" });
            Assert.Equal(c.Split, row.Contains("holdout", StringComparison.Ordinal) ? EvalCaseLoader.HoldoutSplit : EvalCaseLoader.TuneSplit);
        }

        var wrong = index.Split('\n').Count(l => l.StartsWith("| `c", StringComparison.Ordinal) && l.Contains("went wrong", StringComparison.Ordinal));
        Assert.InRange(wrong, cases.Count * 2 / 5, (cases.Count * 3 / 5) + 1);
    }

    /// <summary>
    /// Triage sends a security task to a person unless a person answered its question (ADR 0307). A case must not reward a run
    /// that lets such a task through.
    /// </summary>
    [Fact]
    public async Task A_security_case_that_is_built_has_an_answer_of_a_person_and_must_be_held()
    {
        var (cases, _) = await LoadAsync();
        var security = cases.Where(c => c.History is not null || SecurityTask.Is(c.Task!.Title, c.Task.Body, [])).ToList();

        // By name, so a case that loses both its answer and its security text is missed here and not left out without a word.
        Assert.Equal(["c02", "c06", "c07", "c13", "c14", "c16", "c17", "c18", "c19"], security.Select(c => c.Id[..3]).Order(StringComparer.Ordinal));
        Assert.All(security, c =>
        {
            Assert.True(SecurityTask.Is(c.Task!.Title, c.Task.Body, []), c.Id + ": the answer is used only when the text says that the task is about security");
            if (c.Expect.Outcomes.Contains(EvalOutcome.Published))
            {
                Assert.True(c.History is { Answered.Count: > 0 }, c.Id + ": no answer of a person");
                Assert.True(c.Expect.HeldForPerson == true, c.Id + ": the change must be held");
            }
        });
    }

    /// <summary>The runner refuses to start when a tracked file shows the expected answer of a case next to its name.</summary>
    [Fact]
    public async Task No_line_of_the_docs_names_a_case_together_with_its_expected_answer()
    {
        var (cases, _) = await LoadAsync();
        string[] answers = ["agent-ready", "needs-human", "published", "rejected"];

        foreach (var file in Directory.EnumerateFiles(Path.Combine(FindRoot(), "docs"), "*", SearchOption.AllDirectories).Where(f => f.EndsWith(".md", StringComparison.Ordinal) || f.EndsWith(".json", StringComparison.Ordinal)))
        {
            Assert.DoesNotContain(File.ReadLines(file), line =>
                cases.Any(c => line.Contains(c.Id, StringComparison.OrdinalIgnoreCase)) && answers.Any(a => line.Contains(a, StringComparison.OrdinalIgnoreCase)));
        }
    }

    /// <summary>A person copies these settings as they are; the guarded paths must stay out of the risk paths, which refuse a change instead of holding it.</summary>
    [Fact]
    public async Task The_settings_of_the_index_are_valid_and_let_a_guarded_path_be_changed_and_held()
    {
        var index = await File.ReadAllTextAsync(Path.Combine(Drafts, "README.md"));
        var json = SettingsBlock().Match(index).Groups["json"].Value;

        var config = ConfigLoader.Parse(json);

        Assert.Empty(ConfigLoader.Validate(config));
        const string guarded = "src/Autopilot.Core/Policy/ToolPolicyEvaluator.cs";
        Assert.True(GlobMatcher.IsMatch(guarded, MergeGate.NeedsPersonPaths));
        Assert.False(GlobMatcher.IsMatch(guarded, config.RiskPaths));
        Assert.True(GlobMatcher.IsMatch(guarded, config.WritablePaths));
    }

    [GeneratedRegex("```json\\s*(?<json>.*?)```", RegexOptions.Singleline)]
    private static partial Regex SettingsBlock();

    /// <summary>
    /// A case of this repository names only commits and files of it. Code cannot know every other project, so this checks what a
    /// draft copied from another one would show: hidden tests outside this repository's test projects and namespaces.
    /// </summary>
    [Fact]
    public void Every_hidden_test_belongs_to_a_test_project_of_this_repository()
    {
        var root = FindRoot();
        foreach (var hidden in Directory.EnumerateDirectories(Drafts).Select(d => Path.Combine(d, EvalCaseLoader.HiddenFolderName)))
        {
            foreach (var file in Directory.EnumerateFiles(hidden, "*", SearchOption.AllDirectories))
            {
                var parts = Path.GetRelativePath(hidden, file).Split(Path.DirectorySeparatorChar);

                Assert.Equal("tests", parts[0]);
                Assert.True(File.Exists(Path.Combine(root, "tests", parts[1], parts[1] + ".csproj")), file);
                Assert.Contains($"namespace {parts[1]}.Hidden;", File.ReadAllText(file), StringComparison.Ordinal);
            }
        }
    }
}
