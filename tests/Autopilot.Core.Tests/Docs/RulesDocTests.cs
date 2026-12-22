using System.Text.RegularExpressions;

namespace Autopilot.Core.Tests.Docs;

/// <summary>#189: docs/RULES.md holds the ten engineering rules, each complete, with a review checklist and real code examples.</summary>
[Trait("Category", "Convention")]
public sealed partial class RulesDocTests
{
    private static readonly string Root = FindRoot();

    private static string Rules => File.ReadAllText(Path.Combine(Root, "docs", "RULES.md"));

    [Fact]
    public void Rules_file_exists()
    {
        Assert.True(File.Exists(Path.Combine(Root, "docs", "RULES.md")), "docs/RULES.md is missing");
    }

    [Fact]
    public void States_the_core_rule()
    {
        var text = Rules;
        Assert.Contains("## The core rule", text, StringComparison.Ordinal);
        Assert.Contains("Do in code everything that can be done in code", text, StringComparison.Ordinal);
        Assert.Contains("judgement", text, StringComparison.Ordinal);
        Assert.Contains("language", text, StringComparison.Ordinal);
        Assert.Contains("searching", text, StringComparison.Ordinal);
        Assert.Contains("checked by code", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Has_ten_rules_each_with_statement_why_check_and_example()
    {
        var sections = RuleHeading().Split(Rules).Skip(1).ToList();
        var numbers = RuleHeading().Matches(Rules).Select(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).ToList();

        Assert.Equal(Enumerable.Range(1, 10), numbers);
        string[] titles =
        [
            "Code decides, the model advises",
            "Every model answer has a schema and is validated",
            "Every claim is backed by evidence code can re-check",
            "Steps are idempotent and resumable",
            "Least privilege per role",
            "Prompts and skills are versioned",
            "No secrets anywhere",
            "Independent checks use fresh context",
            "Provider and model independence",
            "Cost and time are limited in code",
        ];
        for (var i = 0; i < titles.Length; i++)
        {
            Assert.Contains($"### {i + 1}. {titles[i]}", Rules, StringComparison.Ordinal);
        }

        foreach (var section in sections.Where((_, i) => i % 2 == 1))
        {
            var body = section.Split("\n## ", 2)[0];
            Assert.Contains("- **Rule.**", body, StringComparison.Ordinal);
            Assert.Contains("- **Why.**", body, StringComparison.Ordinal);
            Assert.Contains("- **Check.**", body, StringComparison.Ordinal);
            Assert.Contains("- **Example.**", body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Has_a_review_checklist()
    {
        var text = Rules;
        var at = text.IndexOf("## Checklist for reviewing a new role, prompt or skill", StringComparison.Ordinal);
        Assert.True(at >= 0, "checklist heading missing");
        Assert.True(text[at..].Split('\n').Count(l => l.StartsWith("- [ ] ", StringComparison.Ordinal)) >= 10);
    }

    [Fact]
    public void Example_files_named_in_the_rules_exist()
    {
        var paths = SourcePath().Matches(Rules).Select(m => m.Groups[1].Value).Distinct().ToList();

        Assert.NotEmpty(paths);
        Assert.All(paths, p => Assert.True(File.Exists(Path.Combine(Root, p)) || Directory.Exists(Path.Combine(Root, p)), $"{p} does not exist"));
    }

    [Fact]
    public void Readme_links_to_the_rules()
    {
        Assert.Contains("(docs/RULES.md)", File.ReadAllText(Path.Combine(Root, "README.md")), StringComparison.Ordinal);
    }

    [Fact]
    public void Rules_file_is_not_empty()
    {
        Assert.False(string.IsNullOrWhiteSpace(Rules));
    }

    [GeneratedRegex(@"^### (\d+)\. ", RegexOptions.Multiline)]
    private static partial Regex RuleHeading();

    [GeneratedRegex(@"`(src/[^`]+)`")]
    private static partial Regex SourcePath();

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Autopilot.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Autopilot.slnx not found");
    }
}
