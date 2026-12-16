using System.Text.RegularExpressions;

namespace Autopilot.Core.Tests.Docs;

public sealed class AdrStructureTests
{
    private static readonly string[] RequiredHeadings =
        ["Status", "Date", "Context", "Decision", "Consequences", "Alternatives considered"];

    private static readonly string[] IndexColumns = ["Number", "Title", "Status", "Date"];

    private static readonly Regex AdrFileName = new(@"^(\d{4})-.+\.md$", RegexOptions.CultureInvariant);
    private static readonly Regex TitleLine = new(@"^#\s+(\d{4})\.\s+\S", RegexOptions.CultureInvariant);

    [Fact]
    public void Every_adr_in_the_repository_has_the_required_structure()
    {
        var problems = Validate(AdrFolder());

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    public static TheoryData<int, string, string, string> ConvertedDecisions => new()
    {
        { 1, "A tool, not a demo", "accepted", "Not recorded" },
        { 2, "Written from scratch", "accepted", "Not recorded" },
        { 3, "Agent runs through Claude Code on a subscription", "superseded by 0195", "Not recorded" },
        { 4, "Local tasks by default, integrations as modules", "accepted", "Not recorded" },
        { 5, "Project settings live in the project, out of the agent's reach", "accepted", "Not recorded" },
        { 6, "Secrets", "accepted", "Not recorded" },
        { 7, "Model per role", "accepted", "Not recorded" },
        { 8, "Licence", "proposed", "Not recorded" },
        { 9, "Visibility", "accepted", "Not recorded" },
        { 10, "Publishing is allowed", "accepted", "2026-11-26" },
        { 11, "Name: Dev Autopilot", "accepted", "2026-11-26" },
        { 15, "Project data lives in a per-user workspace", "accepted", "2026-11-26" },
        { 16, "Pool, jobs, runs and schedule live in the workspace database", "accepted", "2026-11-26" },
        { 17, "Local tasks are the hub; trackers sync to them", "accepted", "2026-11-26" },
        { 18, "Azure DevOps write-back is idempotent, draft-only and checked in words", "accepted", "2026-11-26" },
        { 19, "The UI is a local minimal API with static pages", "accepted", "2026-11-26" },
        { 20, "Adding a project starts from an analysis of the folder", "accepted", "2026-11-26" },
        { 21, "Start the Azure CLI by its full path; import is read only", "accepted", "2026-11-26" },
        { 22, "Rename the product to Autopilot", "accepted", "2026-11-27" },
        { 23, "The UI needs no sign-in on this computer", "accepted", "2026-11-27" },
        { 24, "Unattended pool, pool master and integration branch", "accepted", "2026-11-28" },
        { 25, "External systems are tools of the agent, built when someone asks", "accepted", "2026-11-28" },
        { 26, "Pool tasks do not wait for each other's files; conflicts are resolved before the gate", "accepted", "2026-11-29" },
        { 27, "A task is not triaged while its dependency is still open", "accepted", "2026-11-29" },
        { 28, "A big task runs as vertical slices on one branch, not as new items", "accepted", "2026-11-29" },
    };

    [Theory]
    [MemberData(nameof(ConvertedDecisions))]
    public void Decision_converted_from_decisions_md_has_title_headings_status_and_date(
        int number, string title, string status, string date)
    {
        var prefix = $"{number:D4}-";
        var file = Assert.Single(Directory.GetFiles(AdrFolder(), prefix + "*.md"));
        Assert.Matches(@"^\d{4}-[a-z0-9]+(-[a-z0-9]+)*\.md$", Path.GetFileName(file));
        var lines = File.ReadAllLines(file);

        Assert.Equal($"# {number:D4}. {title}", lines[0]);
        Assert.Equal(RequiredHeadings, Headings(lines));
        Assert.Equal(status, Section(lines, "Status"));
        Assert.Equal(date, Section(lines, "Date"));
    }

    [Fact]
    public void Decision_d003_keeps_why_in_context_trade_off_in_consequences_and_names_the_api_key_runner()
    {
        var lines = File.ReadAllLines(Assert.Single(Directory.GetFiles(AdrFolder(), "0003-*.md")));

        Assert.StartsWith("Why:", Section(lines, "Context"), StringComparison.Ordinal);
        Assert.StartsWith("Trade-off:", Section(lines, "Consequences"), StringComparison.Ordinal);
        Assert.Contains("API-key runner", Section(lines, "Alternatives considered"), StringComparison.Ordinal);
    }

    [Fact]
    public void Issue_loop_trust_rules_adr_is_proposed_and_names_trust_rules_and_guards()
    {
        var file = Assert.Single(Directory.GetFiles(AdrFolder(), "0012-*.md"));
        var lines = File.ReadAllLines(file);

        Assert.Matches(@"^# 0012\. \S", lines[0]);
        Assert.Equal(RequiredHeadings, Headings(lines));
        Assert.Equal("proposed", Section(lines, "Status"));
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}$", Section(lines, "Date"));

        var context = Section(lines, "Context");
        Assert.Contains("untrusted public input", context, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("prompt injection", context, StringComparison.OrdinalIgnoreCase);

        var decision = Section(lines, "Decision");
        foreach (var phrase in new[]
                 {
                     "authors", "label", "per run", "per day", "Stop conditions",
                     "refused", "never instructions", "No loop code is written until a person",
                 })
        {
            Assert.Contains(phrase, decision, StringComparison.OrdinalIgnoreCase);
        }

        var readme = File.ReadAllLines(Path.Combine(AdrFolder(), "README.md"));
        var row = Assert.Single(readme, l => l.Contains("(0012-", StringComparison.Ordinal));
        var cells = Cells(row);
        Assert.Equal("proposed", cells[2]);
        Assert.Equal(Section(lines, "Date"), cells[3]);
    }

    [Fact]
    public void Required_headings_match_the_template()
    {
        var template = File.ReadAllLines(Path.Combine(AdrFolder(), "template.md"));

        Assert.Equal(RequiredHeadings, Headings(template));
    }

    [Fact]
    public void Template_status_lists_proposed_accepted_and_superseded()
    {
        var template = File.ReadAllText(Path.Combine(AdrFolder(), "template.md"));

        Assert.Contains("proposed", template);
        Assert.Contains("accepted", template);
        Assert.Contains("superseded by NNNN", template);
    }

    [Fact]
    public void Readme_index_has_number_title_status_date_columns()
    {
        var readme = File.ReadAllLines(Path.Combine(AdrFolder(), "README.md"));
        var header = readme.FirstOrDefault(l => l.TrimStart().StartsWith("| Number", StringComparison.Ordinal));

        Assert.NotNull(header);
        Assert.Equal(IndexColumns, Cells(header));
    }

    [Fact]
    public void Readme_index_lists_every_adr_file_and_no_missing_file()
    {
        var folder = AdrFolder();
        var onDisk = Directory.GetFiles(folder, "*.md")
            .Select(Path.GetFileName)
            .OfType<string>()
            .Where(n => AdrFileName.IsMatch(n))
            .Order(StringComparer.Ordinal)
            .ToList();
        var linked = File.ReadAllLines(Path.Combine(folder, "README.md"))
            .Where(l => l.TrimStart().StartsWith("| [", StringComparison.Ordinal))
            .Select(l => Regex.Match(Cells(l)[0], @"^\[(\d{4})\]\(([^)]+)\)$", RegexOptions.CultureInvariant))
            .ToList();

        Assert.All(linked, m => Assert.True(m.Success, "index row without a '[NNNN](file)' link"));
        var rows = linked.Select(m => m.Groups[2].Value).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(onDisk, rows);
        Assert.All(linked, m => Assert.StartsWith(m.Groups[1].Value + "-", m.Groups[2].Value, StringComparison.Ordinal));
    }

    [Fact]
    public void Readme_index_row_matches_title_status_and_date_of_its_file()
    {
        var folder = AdrFolder();
        var rows = File.ReadAllLines(Path.Combine(folder, "README.md"))
            .Where(l => l.TrimStart().StartsWith("| [", StringComparison.Ordinal))
            .Select(Cells)
            .ToList();

        foreach (var cells in rows)
        {
            var file = Regex.Match(cells[0], @"\(([^)]+)\)").Groups[1].Value;
            var lines = File.ReadAllLines(Path.Combine(folder, file));

            Assert.Equal(lines[0][(lines[0].IndexOf(". ", StringComparison.Ordinal) + 2)..], cells[1]);
            Assert.Equal(Section(lines, "Status"), cells[2]);
            Assert.Equal(Section(lines, "Date"), cells[3]);
        }
    }

    [Fact]
    public void Readme_states_the_never_edit_and_supersede_rules()
    {
        var readme = File.ReadAllText(Path.Combine(AdrFolder(), "README.md"));

        Assert.Contains("never edited after it is accepted, except for its status", readme);
        Assert.Contains("write a new ADR that supersedes the old one", readme);
        foreach (var heading in RequiredHeadings)
        {
            Assert.Contains(heading, readme);
        }
    }

    [Fact]
    public void Folder_with_only_template_and_readme_passes()
    {
        using var folder = new TempFolder();
        folder.Write("template.md", "# NNNN. Title\n");
        folder.Write("README.md", "# ADRs\n");

        Assert.Empty(Validate(folder.Path));
    }

    [Fact]
    public void Valid_adr_passes()
    {
        using var folder = new TempFolder();
        folder.Write("0001-first.md", Adr(1));

        Assert.Empty(Validate(folder.Path));
    }

    [Fact]
    public void Missing_heading_is_reported()
    {
        using var folder = new TempFolder();
        folder.Write("0001-first.md", Adr(1).Replace("## Consequences\n", "", StringComparison.Ordinal));

        var problem = Assert.Single(Validate(folder.Path));
        Assert.Contains("Consequences", problem);
    }

    [Fact]
    public void Number_different_from_file_prefix_is_reported()
    {
        using var folder = new TempFolder();
        folder.Write("0002-second.md", Adr(3));

        var problem = Assert.Single(Validate(folder.Path));
        Assert.Contains("0003", problem);
        Assert.Contains("0002", problem);
    }

    [Fact]
    public void Duplicate_number_is_reported()
    {
        using var folder = new TempFolder();
        folder.Write("0001-first.md", Adr(1));
        folder.Write("0001-other.md", Adr(1));

        var problem = Assert.Single(Validate(folder.Path));
        Assert.Contains("0001", problem);
        Assert.Contains("more than one", problem);
    }

    [Fact]
    public void Adr_without_numbered_title_is_reported()
    {
        using var folder = new TempFolder();
        folder.Write("0001-first.md", Adr(1).Replace("# 0001. Decision", "# Decision", StringComparison.Ordinal));

        var problem = Assert.Single(Validate(folder.Path));
        Assert.Contains("title", problem);
    }

    // Also called by AdrNumberRepairTests, on the folder the repair step leaves.
    internal static List<string> Validate(string folder)
    {
        var problems = new List<string>();
        var files = Directory.GetFiles(folder, "*.md")
            .Select(Path.GetFileName)
            .OfType<string>()
            .Where(n => !n.Equals("template.md", StringComparison.OrdinalIgnoreCase)
                && !n.Equals("README.md", StringComparison.OrdinalIgnoreCase))
            .Where(n => AdrFileName.IsMatch(n))
            .Order(StringComparer.Ordinal)
            .ToList();

        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in files)
        {
            var prefix = AdrFileName.Match(name).Groups[1].Value;
            var lines = File.ReadAllLines(Path.Combine(folder, name));

            var title = lines.Select(l => TitleLine.Match(l)).FirstOrDefault(m => m.Success);
            if (title is null)
            {
                problems.Add($"{name}: no title line of the form '# NNNN. Title'.");
            }
            else if (title.Groups[1].Value != prefix)
            {
                problems.Add($"{name}: number {title.Groups[1].Value} in the title does not equal the file prefix {prefix}.");
            }

            var headings = Headings(lines);
            foreach (var missing in RequiredHeadings.Where(h => !headings.Contains(h, StringComparer.Ordinal)))
            {
                problems.Add($"{name}: missing heading '## {missing}'.");
            }

            if (seen.TryGetValue(prefix, out var first))
            {
                problems.Add($"{name}: number {prefix} is used by more than one ADR (also {first}).");
            }
            else
            {
                seen[prefix] = name;
            }
        }

        return problems;
    }

    private static List<string> Headings(IEnumerable<string> lines) =>
        lines.Where(l => l.StartsWith("## ", StringComparison.Ordinal))
            .Select(l => l[3..].Trim())
            .ToList();

    private static string Section(string[] lines, string heading)
    {
        var start = Array.IndexOf(lines, "## " + heading);
        Assert.True(start >= 0, $"missing heading '## {heading}'");
        return string.Join("\n", lines.Skip(start + 1).TakeWhile(l => !l.StartsWith("## ", StringComparison.Ordinal)))
            .Trim();
    }

    private static List<string> Cells(string row) =>
        row.Trim().Trim('|').Split('|').Select(c => c.Trim()).ToList();

    private static string Adr(int number) =>
        $"# {number:D4}. Decision\n\n" +
        string.Concat(RequiredHeadings.Select(h => $"## {h}\n\ntext\n\n"));

    private static string AdrFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var adr = Path.Combine(dir.FullName, "docs", "adr");
            if (File.Exists(Path.Combine(adr, "template.md")))
            {
                return adr;
            }
        }

        throw new DirectoryNotFoundException("docs/adr with template.md was not found above the test folder.");
    }

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "adr-" + Guid.NewGuid().ToString("N"));

        public TempFolder() => Directory.CreateDirectory(Path);

        public void Write(string name, string content) => File.WriteAllText(System.IO.Path.Combine(Path, name), content);

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
