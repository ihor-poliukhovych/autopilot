using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;

namespace Autopilot.Core.Tests.Knowledge;

public sealed class RepoAssetKnowledgeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "repokb-" + Guid.NewGuid().ToString("N"));

    public RepoAssetKnowledgeTests()
    {
        Directory.CreateDirectory(_root);
        Write("CLAUDE.md", "# Rules\nBe careful.");
        Write(".github/copilot-instructions.md", "Use tabs.");
        Write(".claude/skills/deploy/SKILL.md", "---\nname: deploy-app\ndescription: \"Deploys the app, safely\"\n---\nLong secret body\nmore");
        Write(".claude/commands/review.md", "# Review the diff\nLong body line");
        Write(".claude/agents/helper.md", "\nFirst real line\nsecond");
        Write(".mcp.json", "{}");
        Write(".claude/settings.json", "{}");
        Write(".claude/settings.local.json", "{}");
    }

    public void Dispose() => Directory.Delete(_root, true);

    private void Write(string rel, string content)
    {
        var path = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public void None_gives_no_entries_even_with_assets() =>
        Assert.Empty(RepoAssetKnowledge.Build(_root, RepoAssets.None));

    [Fact]
    public void Unknown_value_is_rejected() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => RepoAssetKnowledge.Build(_root, "all"));

    [Fact]
    public void Rules_only_gives_always_on_rule_entries()
    {
        var entries = RepoAssetKnowledge.Build(_root, RepoAssets.Rules);
        Assert.Equal(new[] { ".github/copilot-instructions.md", "CLAUDE.md" }, entries.Select(e => e.Path));
        Assert.All(entries, e => { Assert.Equal("rule", e.Kind); Assert.True(e.Always); });
        Assert.Contains("Be careful.", entries.Single(e => e.Path == "CLAUDE.md").Body);
    }

    [Fact]
    public void Rules_and_skills_adds_skill_entries_with_title_and_description_only()
    {
        var entries = RepoAssetKnowledge.Build(_root, RepoAssets.RulesAndSkills);
        var skills = entries.Where(e => e.Kind == "skill").ToList();
        Assert.Equal(3, skills.Count);
        Assert.Equal(2, entries.Count(e => e.Kind == "rule" && e.Always));

        var deploy = skills.Single(e => e.Path == ".claude/skills/deploy/SKILL.md");
        Assert.Equal("deploy-app", deploy.Title);
        Assert.Equal("Deploys the app, safely", deploy.Body);
        Assert.False(deploy.Always);

        var review = skills.Single(e => e.Path == ".claude/commands/review.md");
        Assert.Equal("review", review.Title);
        Assert.Equal("Review the diff", review.Body);

        var helper = skills.Single(e => e.Path == ".claude/agents/helper.md");
        Assert.Equal("helper", helper.Title);
        Assert.Equal("First real line", helper.Body);
    }

    [Theory]
    [InlineData(RepoAssets.Rules)]
    [InlineData(RepoAssets.RulesAndSkills)]
    public void Mcp_and_settings_files_never_produce_entries(string value)
    {
        var paths = RepoAssetKnowledge.Build(_root, value).Select(e => e.Path).ToList();
        Assert.DoesNotContain(paths, p => p.Contains("settings") || p.Contains(".mcp.json"));
    }

    [Fact]
    public void Paths_are_relative_with_forward_slashes_and_ordered()
    {
        var paths = RepoAssetKnowledge.Build(_root, RepoAssets.RulesAndSkills).Select(e => e.Path).ToList();
        Assert.All(paths, p => { Assert.DoesNotContain('\\', p); Assert.False(Path.IsPathRooted(p)); });
        Assert.Equal(paths.Order(StringComparer.Ordinal), paths);
    }

    [Fact]
    public void Selected_files_are_given_with_none_and_nothing_else_is()
    {
        Write(".claude/rules/code-style.md", "Use tabs.");
        var entries = RepoAssetKnowledge.Build(_root, RepoAssets.None, [".claude/rules/code-style.md"]);
        var entry = Assert.Single(entries);
        Assert.Equal(".claude/rules/code-style.md", entry.Path);
        Assert.Equal("rule", entry.Kind);
        Assert.True(entry.Always);
    }

    [Fact]
    public void A_selected_skill_file_is_given_as_a_skill()
    {
        var entry = Assert.Single(RepoAssetKnowledge.Build(_root, RepoAssets.None, [".claude/skills/deploy/SKILL.md"]));
        Assert.Equal("skill", entry.Kind);
    }

    [Fact]
    public void Mcp_settings_missing_and_outside_paths_are_never_given_even_when_selected()
    {
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "outside-" + Guid.NewGuid().ToString("N") + ".md"), "x");
        var entries = RepoAssetKnowledge.Build(_root, RepoAssets.None,
            [".mcp.json", ".claude/settings.json", "missing.md", "../outside.md", "src/App.cs"]);
        Assert.Empty(entries);
    }

    [Fact]
    public void Selected_files_add_to_a_group_without_duplicates_and_accept_backslashes()
    {
        var entries = RepoAssetKnowledge.Build(_root, RepoAssets.Rules, ["CLAUDE.md", ".github\\copilot-instructions.md"]);
        Assert.Equal(2, entries.Count);
        Assert.Equal(entries.Select(e => e.Path).Distinct().Count(), entries.Count);
    }

    [Fact]
    public void Worktree_copies_do_not_reach_the_agent_through_a_group()
    {
        Write(".claude/worktrees/x/CLAUDE.md", "copy");
        Assert.DoesNotContain(RepoAssetKnowledge.Build(_root, RepoAssets.RulesAndSkills), e => e.Path.Contains("worktrees"));
    }
}
