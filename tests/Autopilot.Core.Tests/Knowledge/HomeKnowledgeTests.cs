using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Prompts;

namespace Autopilot.Core.Tests.Knowledge;

/// <summary>ADR 0129: the workspace home folder is read after the project's knowledge and never from the real profile in tests.</summary>
public sealed class HomeKnowledgeTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12], "home");

    public HomeKnowledgeTests()
    {
        Write("AGENTS.md", "# Index\nHome index text.");
        Write("CLAUDE.md", "# Other\nIgnored when AGENTS.md exists.");
        Write("knowledge/rules/shared.md", "---\ntitle: Shared\nkind: rule\nalways: true\n---\nHome shared rule.");
        Write("knowledge/rules/home-only.md", "---\ntitle: HomeOnly\nkind: rule\nalways: true\n---\nHome only rule.");
        Write("notes/secret.md", "Not read: outside the index and knowledge/.");
    }

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(_home)!, true); } catch (IOException) { }
    }

    private void Write(string rel, string text)
    {
        var file = Path.Combine(_home, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private static KbEntry Project(string rel, string body, bool always = true) =>
        new() { Path = $"docs/knowledge/{rel}", Title = rel, Kind = "rule", Always = always, Body = body };

    [Fact]
    public void Reads_the_index_file_and_the_knowledge_folder_only_with_a_home_prefix()
    {
        var result = HomeKnowledge.Load(true, _home);

        Assert.Null(result.Warning);
        Assert.Equal(["home/AGENTS.md", "home/rules/home-only.md", "home/rules/shared.md"], result.Entries.Select(e => e.Path).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(result.Entries, e => e.Body.Contains("Not read", StringComparison.Ordinal) || e.Body.Contains("Ignored", StringComparison.Ordinal));
        Assert.Equal(12, result.Hash.Length);
        Assert.Equal(result.Hash, HomeKnowledge.Load(true, _home).Hash);
    }

    [Fact]
    public void Falls_back_to_CLAUDE_md_when_there_is_no_AGENTS_md()
    {
        File.Delete(Path.Combine(_home, "AGENTS.md"));

        Assert.Contains(HomeKnowledge.Load(true, _home).Entries, e => e.Path == "home/CLAUDE.md");
    }

    [Fact]
    public void A_project_entry_at_the_same_path_overrides_the_home_entry_and_comes_first()
    {
        var project = new List<KbEntry> { Project("rules/shared.md", "Project shared rule.") };
        var all = project.Concat(HomeKnowledge.Overlay(project, HomeKnowledge.Load(true, _home).Entries)).ToList();

        Assert.DoesNotContain(all, e => e.Path == "home/rules/shared.md");
        Assert.Contains(all, e => e.Path == "home/rules/home-only.md");
        Assert.Equal("docs/knowledge/rules/shared.md", all[0].Path);

        var prompt = KbPromptSection.Render(all, AgentRole.Implementer);
        Assert.Contains("Project shared rule.", prompt);
        Assert.DoesNotContain("Home shared rule.", prompt);
        Assert.Contains("Home only rule.", prompt);
        Assert.Contains($"{KbPromptSection.HomeHeading} (content hash {HomeKnowledge.Hash(all.Where(HomeKnowledge.IsHome))})", prompt);
    }

    [Fact]
    public void The_token_budget_counts_both_sources_and_the_project_entries_come_first()
    {
        var big = new string('x', KbPromptSection.TokenBudget * 4 - 8);
        var project = new List<KbEntry> { Project("rules/big.md", big) };
        var all = project.Concat(HomeKnowledge.Overlay(project, HomeKnowledge.Load(true, _home).Entries)).ToList();

        var chosen = KbPromptSection.Choose(all, AgentRole.Implementer).Items.Select(i => i.Entry.Path).ToList();

        Assert.Contains("docs/knowledge/rules/big.md", chosen);
        Assert.DoesNotContain(chosen, p => p.StartsWith("home/", StringComparison.Ordinal));
    }

    [Fact]
    public void A_project_with_home_false_gets_no_home_entries()
    {
        Assert.False(HomeKnowledge.Resolve(new AutopilotConfig { Home = false }));
        Assert.True(HomeKnowledge.Resolve(new AutopilotConfig()));
        Assert.Empty(HomeKnowledge.Load(HomeKnowledge.Resolve(new AutopilotConfig { Home = false }), _home).Entries);
    }

    [Fact]
    public void The_home_setting_survives_a_settings_save()
    {
        var folder = Path.Combine(Path.GetDirectoryName(_home)!, "cfg");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "autopilot.json");
        ConfigLoader.SaveFile(new AutopilotConfig { Home = false }, file);

        Assert.Contains("\"home\": false", File.ReadAllText(file));
    }

    [Fact]
    public void A_missing_folder_gives_no_entries_and_no_warning()
    {
        var result = HomeKnowledge.Load(true, Path.Combine(_home, "nope"));

        Assert.Empty(result.Entries);
        Assert.Null(result.Warning);
    }

    [Fact]
    public void An_unreadable_folder_gives_a_warning_and_does_not_throw()
    {
        var result = HomeKnowledge.Load(true, _home + "\0bad");

        Assert.Empty(result.Entries);
        Assert.NotNull(result.Warning);
    }
}
