using System.Text.RegularExpressions;

namespace Autopilot.Cli.Tests;

/// <summary>
/// docs/ROADMAP.md lists nothing as planned without an issue, and the links in the docs resolve. Planned ideas that have
/// no issue yet go under the "Ideas (no issue yet)" heading, which the check skips.
/// </summary>
public sealed partial class DocsRoadmapTests
{
    private static readonly string[] CommittedSections = ["## In progress", "## Next"];

    [Fact]
    public void Every_item_under_in_progress_and_next_names_an_issue()
    {
        var roadmap = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "ROADMAP.md")).Replace("\r\n", "\n");
        var failures = new List<string>();

        foreach (var heading in CommittedSections)
        {
            var body = Section(roadmap, heading);
            Assert.True(body is not null, $"docs/ROADMAP.md has no \"{heading}\" section.");

            var items = body!.Split('\n').Where(l => l.StartsWith("- ", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(items);
            failures.AddRange(items.Where(i => !IssueReference().IsMatch(i)).Select(i => $"{heading}: {i}"));
        }

        Assert.True(failures.Count == 0,
            "These roadmap items cite no issue (add `#<number>`, or move the item under \"## Ideas (no issue yet)\"):"
            + Environment.NewLine + string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public void The_roadmap_keeps_ideas_without_an_issue_under_their_own_heading()
    {
        var roadmap = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "ROADMAP.md")).Replace("\r\n", "\n");
        Assert.NotNull(Section(roadmap, "## Ideas (no issue yet)"));
    }

    [Fact]
    public void Relative_links_in_the_docs_and_the_readme_point_at_files_that_exist()
    {
        var root = RepoRoot();
        var files = Directory.EnumerateFiles(Path.Combine(root, "docs"), "*.md", SearchOption.TopDirectoryOnly)
            .Append(Path.Combine(root, "README.md"))
            .ToList();
        var missing = new List<string>();

        foreach (var file in files)
        {
            var text = InlineCode().Replace(CodeFence().Replace(File.ReadAllText(file), ""), "");
            foreach (Match m in MarkdownLink().Matches(text))
            {
                var target = m.Groups[1].Value.Trim();
                if (target.Length == 0 || target.StartsWith('#') || target.Contains("://", StringComparison.Ordinal)
                    || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var path = Uri.UnescapeDataString(target.Split('#', '?')[0]);
                var full = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, path));
                if (!File.Exists(full) && !Directory.Exists(full))
                {
                    missing.Add($"{Path.GetRelativePath(root, file)} -> {target}");
                }
            }
        }

        Assert.True(missing.Count == 0, "Links to missing files:" + Environment.NewLine + string.Join(Environment.NewLine, missing));
    }

    /// <summary>The text under a level-2 heading, up to the next level-2 heading; null when the heading is missing.</summary>
    private static string? Section(string markdown, string heading)
    {
        var start = markdown.IndexOf(heading + "\n", StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        var body = start + heading.Length;
        var next = markdown.IndexOf("\n## ", body, StringComparison.Ordinal);
        return next < 0 ? markdown[body..] : markdown[body..next];
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Autopilot.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }

    [GeneratedRegex(@"#\d+")]
    private static partial Regex IssueReference();

    [GeneratedRegex(@"\]\(([^)\s]+)\)")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"```.*?```", RegexOptions.Singleline)]
    private static partial Regex CodeFence();

    [GeneratedRegex(@"`[^`\n]*`")]
    private static partial Regex InlineCode();
}
