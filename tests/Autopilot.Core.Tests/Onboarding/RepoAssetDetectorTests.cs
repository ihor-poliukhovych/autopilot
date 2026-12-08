using Autopilot.Core.Onboarding;

namespace Autopilot.Core.Tests.Onboarding;

public sealed class RepoAssetDetectorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "assets-" + Guid.NewGuid().ToString("N"));

    public RepoAssetDetectorTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    private void Write(string rel, string content)
    {
        var path = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public void Empty_repository_gives_empty_list() => Assert.Empty(RepoAssetDetector.Detect(_root));

    [Fact]
    public void Claude_and_agents_md_found_at_root_and_in_subfolders_as_rules()
    {
        Write("CLAUDE.md", "a");
        Write("AGENTS.md", "bb");
        Write("src/x/CLAUDE.md", "ccc");
        Write("src/x/AGENTS.md", "dddd");
        var assets = RepoAssetDetector.Detect(_root);
        Assert.Equal(4, assets.Count);
        Assert.All(assets, a => Assert.Equal(RepoAssetGroup.RulesAndInstructions, a.Group));
        Assert.Contains(assets, a => a.RelativePath == "src/x/CLAUDE.md");
    }

    [Fact]
    public void Skills_commands_and_agents_are_grouped_together()
    {
        Write(".claude/skills/s/SKILL.md", "s");
        Write(".claude/commands/c.md", "c");
        Write(".claude/agents/a.md", "a");
        var assets = RepoAssetDetector.Detect(_root);
        Assert.Equal(3, assets.Count);
        Assert.All(assets, a => Assert.Equal(RepoAssetGroup.SkillsAndCommands, a.Group));
    }

    [Fact]
    public void Settings_and_mcp_json_are_mcp_config_and_settings()
    {
        Write(".claude/settings.json", "{}");
        Write(".claude/settings.local.json", "{}");
        Write(".mcp.json", "{}");
        var assets = RepoAssetDetector.Detect(_root);
        Assert.Equal(3, assets.Count);
        Assert.All(assets, a => Assert.Equal(RepoAssetGroup.McpConfigAndSettings, a.Group));
    }

    [Fact]
    public void Editor_rule_files_are_rules_and_instructions()
    {
        Write(".cursorrules", "x");
        Write(".cursor/rules/r.mdc", "x");
        Write(".github/copilot-instructions.md", "x");
        var assets = RepoAssetDetector.Detect(_root);
        Assert.Equal(3, assets.Count);
        Assert.All(assets, a => Assert.Equal(RepoAssetGroup.RulesAndInstructions, a.Group));
    }

    [Fact]
    public void Sizes_match_real_file_sizes_and_other_files_are_ignored()
    {
        Write("CLAUDE.md", new string('x', 1234));
        Write("README.md", "ignored");
        Write("node_modules/p/CLAUDE.md", "ignored");
        var assets = RepoAssetDetector.Detect(_root);
        var a = Assert.Single(assets);
        Assert.Equal(new FileInfo(Path.Combine(_root, "CLAUDE.md")).Length, a.SizeBytes);
        Assert.Equal(1234, a.SizeBytes);
    }

    [Fact]
    public void Detection_does_not_change_the_repository()
    {
        Write("CLAUDE.md", "a");
        Write(".claude/settings.json", "{}");
        var before = Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories).Order().ToList();
        RepoAssetDetector.Detect(_root);
        var after = Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories).Order().ToList();
        Assert.Equal(before, after);
    }

    [Fact]
    public void Claude_rules_folder_is_found_with_nested_files_as_rules()
    {
        Write(".claude/rules/code-style.md", "a");
        Write(".claude/rules/backend/api.md", "bb");
        Write(".claude/rules/notes.txt", "not a rule file");
        var assets = RepoAssetDetector.Detect(_root);
        Assert.Equal([".claude/rules/backend/api.md", ".claude/rules/code-style.md"], assets.Select(a => a.RelativePath));
        Assert.All(assets, a => Assert.Equal(RepoAssetGroup.RulesAndInstructions, a.Group));
    }

    [Fact]
    public void Claude_worktrees_are_not_scanned()
    {
        Write("CLAUDE.md", "real");
        Write(".claude/worktrees/feature/CLAUDE.md", "copy");
        Write(".claude/worktrees/feature/.claude/rules/x.md", "copy");
        Assert.Equal(["CLAUDE.md"], RepoAssetDetector.Detect(_root).Select(a => a.RelativePath));
    }

    [Fact]
    public void A_nested_checkout_with_a_git_file_is_not_scanned()
    {
        Write("CLAUDE.md", "real");
        Write("wt/other/.git", "gitdir: ../../.git/worktrees/other");
        Write("wt/other/CLAUDE.md", "copy");
        Assert.Equal(["CLAUDE.md"], RepoAssetDetector.Detect(_root).Select(a => a.RelativePath));
    }
}
