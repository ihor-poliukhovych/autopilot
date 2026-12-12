using System.Text.RegularExpressions;
using Autopilot.Cli.Commands;
using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;

namespace Autopilot.Cli.Tests;

/// <summary>The doc sections "Survives a restart" (SAFETY.md), "Upgrading" (UPDATE.md) and "A configuration example" (POOL.md) must match the code.</summary>
public sealed class ReadmeRestartAndConfigTests
{
    private static string Safety => ReadmeAgentSectionTests.DocText("SAFETY.md");
    private static string Pool => ReadmeAgentSectionTests.DocText("POOL.md");
    private static string Update => ReadmeAgentSectionTests.DocText("UPDATE.md");

    [Fact]
    public void Survives_a_restart_sits_next_to_the_limits_section_and_covers_every_case()
    {
        var readme = Safety;
        var limits = readme.IndexOf("## Limits are enforced, not requested", StringComparison.Ordinal);
        var restart = readme.IndexOf("## Survives a restart", StringComparison.Ordinal);
        Assert.True(limits >= 0 && restart > limits);
        Assert.DoesNotContain("\n## Evaluation", readme[limits..restart]);

        var section = ReadmeAgentSectionTests.Section(readme, "## Survives a restart");
        foreach (var word in new[] { "heartbeat", "RunLeftovers", "checkpoint", "usage limit", "operating system job", "timeoutMinutes", "at least once", "does not survive" })
        {
            Assert.Contains(word, section, StringComparison.OrdinalIgnoreCase);
        }

        var bullets = section.Split('\n').Where(l => l.StartsWith("- **", StringComparison.Ordinal)).ToList();
        Assert.Equal(5, bullets.Count);
    }

    [Fact]
    public void Every_claim_in_Survives_a_restart_links_to_a_decision_or_a_docs_file()
    {
        var section = ReadmeAgentSectionTests.Section(Safety, "## Survives a restart");
        var items = Regex.Split(section, @"\n(?=- \*\*)").Skip(1);
        foreach (var item in items)
        {
            Assert.Matches(@"\]\((\.\./DECISIONS\.md|[A-Z-]+\.md[^)]*)\)", item);
        }

        foreach (var id in new[] { "D-041", "D-059", "D-062", "D-063", "D-065" })
        {
            Assert.Contains($"[{id}](../DECISIONS.md)", section);
            Assert.Contains($"## {id} ", File.ReadAllText(Path.Combine(ReadmeAgentSectionTests.RepoRoot(), "DECISIONS.md")));
        }
    }

    [Fact]
    public void Restart_numbers_match_the_code()
    {
        Assert.Equal(TimeSpan.FromMinutes(3), Autopilot.Core.Pool.PoolStateStore.DefaultStaleAfter);
        Assert.Equal(TimeSpan.FromSeconds(30), new Autopilot.Core.Pool.PoolRunOptions().HeartbeatInterval);
        Assert.True(new PoolRetryConfig().Continue);
        var section = ReadmeAgentSectionTests.Section(Safety, "## Survives a restart");
        Assert.Contains("every 30 seconds", section);
        Assert.Contains("3 minutes", section);
    }

    [Fact]
    public void Upgrading_block_quotes_the_real_workspace_error()
    {
        var upgrading = ReadmeAgentSectionTests.Section(Update, "## Upgrading");
        Assert.Contains("autopilot update", upgrading);
        Assert.Contains("dotnet tool update", upgrading);
        var source = File.ReadAllText(Path.Combine(ReadmeAgentSectionTests.RepoRoot(), "src", "Autopilot.Core", "Workspace", "Workspace.cs"));
        Assert.Contains("has migration {version} ('{name}'), which this build of Autopilot does not have.", source);
        Assert.Contains("The workspace database <path> has migration N ('name'), which this build of Autopilot does not have.", Regex.Replace(upgrading, @"\s+", " "));
    }

    [Fact]
    public void Configuration_example_loads_through_ConfigLoader_without_problems()
    {
        var config = ConfigLoader.Parse(ExcerptJson());
        Assert.Empty(ConfigLoader.Validate(config));
        Assert.Equal(PipelineRegistry.Simple, config.Pipeline);
        Assert.Equal(2, config.Pool.OnFailure.PolicyFor(StepFailureKind.TestFailure).Retries);
        Assert.Equal(90, config.Roles.Implementer.TimeoutMinutes);
    }

    [Fact]
    public void Configuration_example_shows_the_real_pipelines_output()
    {
        var section = ReadmeAgentSectionTests.Section(Pool, "## A configuration example");
        var expected = PipelinesCommand.RenderList([PipelineRegistry.Get(PipelineRegistry.Simple)]);
        Assert.Contains(expected.Replace("\r\n", "\n"), section.Replace("\r\n", "\n"));
    }

    [Fact]
    public void Relative_links_in_the_new_sections_point_to_files_and_headings_that_exist()
    {
        var root = ReadmeAgentSectionTests.RepoRoot();
        var docs = Path.Combine(root, "docs");
        var text = string.Join("\n", new[]
        {
            ReadmeAgentSectionTests.Section(Update, "## Upgrading"),
            ReadmeAgentSectionTests.Section(Safety, "## Survives a restart"),
            ReadmeAgentSectionTests.Section(Pool, "## A configuration example"),
        });
        var links = Regex.Matches(text, @"\]\(((?!https?:)[^)\s#]+)(#[^)\s]+)?\)").Select(m => (m.Groups[1].Value, m.Groups[2].Value)).Distinct().ToList();
        Assert.NotEmpty(links);
        foreach (var (file, anchor) in links)
        {
            var path = Path.GetFullPath(Path.Combine(docs, file));
            Assert.True(File.Exists(path), $"{file} does not exist.");
            if (anchor.Length > 0)
            {
                var slugs = File.ReadAllLines(path).Where(l => l.StartsWith('#')).Select(Slug).ToHashSet();
                Assert.True(slugs.Contains(anchor[1..]), $"{file} has no heading for {anchor}.");
            }
        }
    }

    private static string Slug(string heading)
    {
        var text = heading.TrimStart('#').Trim().ToLowerInvariant();
        text = Regex.Replace(text, @"[^\p{L}\p{N} _-]", string.Empty);
        return text.Replace(' ', '-');
    }

    private static string ExcerptJson()
    {
        var section = ReadmeAgentSectionTests.Section(Pool, "## A configuration example");
        var match = Regex.Match(section, "```json\\r?\\n(.*?)```", RegexOptions.Singleline);
        Assert.True(match.Success, "The configuration example has no json block.");
        return match.Groups[1].Value;
    }
}
