using Autopilot.AzureDevOps.Mcp;
using Autopilot.Core.Diagnostics;

namespace Autopilot.Cli.Tests;

/// <summary>
/// The README tells an agent how to use this repository, and AGENTS.md and CLAUDE.md point to that section.
/// </summary>
public sealed class ReadmeAgentSectionTests
{
    private const string Heading = "## For agents using this repository";

    [Fact]
    public void Readme_has_the_agent_section_with_cli_mcp_and_issue_guidance()
    {
        var section = Section(ReadmeText(), Heading);
        Assert.Contains("ihor-poliukhovych/autopilot", section);
        Assert.Contains("Do not edit Autopilot's source", section);
        Assert.Contains("GitHub issue", section);
        Assert.Contains("MCP", section);
        Assert.Contains("autopilot pool run", section);
        Assert.Contains("gh issue create", section);
    }

    [Fact]
    public void Readme_reporting_section_names_the_templates_and_what_to_include()
    {
        var section = Section(DocText("REPORTING.md"), "## Reporting a problem or an idea");
        foreach (var template in new[] { "bug_report.yml", "feature_request.yml", "autopilot --version", "/api/state", "Feedback button" })
        {
            Assert.Contains(template, section);
        }

        Assert.True(File.Exists(Path.Combine(RepoRoot(), ".github", "ISSUE_TEMPLATE", "bug_report.yml")));
        Assert.True(File.Exists(Path.Combine(RepoRoot(), ".github", "ISSUE_TEMPLATE", "feature_request.yml")));
    }

    [Fact]
    public void Readme_mcp_section_lists_every_tool_of_both_servers_and_nothing_else()
    {
        var section = Section(DocText("MCP.md"), "## The MCP server");
        foreach (var tool in DiagnosticsMcp.ToolNames.Concat(AzureDevOpsMcpServer.ToolNames))
        {
            Assert.Contains($"| `{tool}` |", section);
        }

        var listed = System.Text.RegularExpressions.Regex.Matches(section, @"^\| `([a-z_]+)` \|", System.Text.RegularExpressions.RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(DiagnosticsMcp.ToolNames.Count + AzureDevOpsMcpServer.ToolNames.Count, listed.Count);
        Assert.Contains("claude mcp add diagnostics -- autopilot mcp diagnostics --project", section);
        Assert.Contains("\"mcpServers\"", section);
    }

    [Theory]
    [InlineData("AGENTS.md")]
    [InlineData("CLAUDE.md")]
    public void Root_agent_files_point_to_the_readme_section(string file)
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), file));
        Assert.Contains("README.md#for-agents-using-this-repository", text);
        Assert.Contains("do not edit Autopilot's source", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CONTRIBUTING.md", text);
    }

    internal static string DocText(string file) => File.ReadAllText(Path.Combine(RepoRoot(), "docs", file));

    internal static string ReadmeText() => File.ReadAllText(Path.Combine(RepoRoot(), "README.md"));

    internal static string Section(string readme, string heading)
    {
        var at = readme.IndexOf(heading, StringComparison.Ordinal);
        Assert.True(at >= 0, $"README.md has no \"{heading}\" section.");
        var next = readme.IndexOf("\n## ", at + heading.Length, StringComparison.Ordinal);
        return next < 0 ? readme[at..] : readme[at..next];
    }

    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Autopilot.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
