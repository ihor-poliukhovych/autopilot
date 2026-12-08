using Autopilot.Core.Config;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

public sealed class ProjectAddRepoAssetsTests : IDisposable
{
    private const string RulesQuestion = "rules and instructions files?";
    private const string SkillsQuestion = "skills and commands files?";

    private static readonly Dictionary<string, string> AllGroups = new()
    {
        ["CLAUDE.md"] = "rules here",
        [".claude/skills/build/SKILL.md"] = "skill",
        [".claude/settings.json"] = "{}",
        [".mcp.json"] = "{}",
    };

    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string WorkspacePath => _temp.Combine("ws");

    private string SettingsPath => Path.Combine(WorkspacePath, "projects", "demo", "autopilot.json");

    private async Task<(int Exit, string Out, string Err)> AddAsync(string repoRoot, string input, bool interactive = true, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(new StringReader(input), output, error)
        {
            DoctorChecksTools = false,
            IsInputInteractive = () => interactive,
        };
        var exit = await CliApp.RunAsync(["project", "add", "demo", "--repo", repoRoot, .. args, "--workspace", WorkspacePath], context);
        return (exit, output.ToString(), error.ToString());
    }

    private static List<string> RepoFiles(string root) =>
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Where(p => !p.Replace('\\', '/').Contains("/.git/", StringComparison.Ordinal) && !p.EndsWith(".git", StringComparison.Ordinal))
            .Select(p => p + "|" + (File.Exists(p) ? File.GetLastWriteTimeUtc(p).Ticks : 0))
            .Order().ToList();

    private string SavedRepoAssets() => ConfigLoader.LoadFile(SettingsPath).RepoAssets;

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("n\n")]
    [InlineData("maybe\n")]
    public async Task Default_answer_is_no_and_saves_none(string input)
    {
        using var repo = await TestRepo.CreateAsync(AllGroups);

        var result = await AddAsync(repo.Root, input);

        Assert.Equal(0, result.Exit);
        Assert.Contains(RulesQuestion, result.Out);
        Assert.DoesNotContain(SkillsQuestion, result.Out);
        Assert.Equal(RepoAssets.None, SavedRepoAssets());
    }

    [Fact]
    public async Task Rules_yes_and_skills_no_saves_rules_and_lists_every_asset_without_writing_the_repository()
    {
        using var repo = await TestRepo.CreateAsync(AllGroups);
        var before = RepoFiles(repo.Root);

        var result = await AddAsync(repo.Root, "y\nn\n");

        Assert.Equal(0, result.Exit);
        Assert.Contains("CLAUDE.md  10 B  rules and instructions", result.Out);
        Assert.Contains(".claude/skills/build/SKILL.md  5 B  skills and commands", result.Out);
        Assert.Contains(".claude/settings.json  2 B  MCP config and settings (not selectable)", result.Out);
        Assert.Contains(".mcp.json  2 B  MCP config and settings (not selectable)", result.Out);
        Assert.Contains(RulesQuestion, result.Out);
        Assert.Contains(SkillsQuestion, result.Out);
        Assert.DoesNotContain("mcp config and settings files? [", result.Out, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(RepoAssets.Rules, SavedRepoAssets());
        Assert.Contains("\"repoAssets\": \"rules\"", File.ReadAllText(SettingsPath));
        Assert.Equal(before, RepoFiles(repo.Root));
    }

    [Fact]
    public async Task Rules_and_skills_yes_saves_rules_plus_skills()
    {
        using var repo = await TestRepo.CreateAsync(AllGroups);

        var result = await AddAsync(repo.Root, "y\nyes\n");

        Assert.Equal(0, result.Exit);
        Assert.Equal(RepoAssets.RulesAndSkills, SavedRepoAssets());
    }

    [Fact]
    public async Task Skills_question_is_not_asked_when_rules_is_no_or_when_there_are_no_skills()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["AGENTS.md"] = "rules" });

        var result = await AddAsync(repo.Root, "y\ny\n");

        Assert.Contains(RulesQuestion, result.Out);
        Assert.DoesNotContain(SkillsQuestion, result.Out);
        Assert.Equal(RepoAssets.Rules, SavedRepoAssets());
    }

    [Fact]
    public async Task Warning_constant_is_shown_before_the_question()
    {
        using var repo = await TestRepo.CreateAsync(AllGroups);

        var result = await AddAsync(repo.Root, "n\n");

        var warning = result.Out.IndexOf(RepoAssets.PromptInjectionWarning, StringComparison.Ordinal);
        Assert.True(warning >= 0);
        Assert.True(warning < result.Out.IndexOf(RulesQuestion, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(".mcp.json")]
    [InlineData(".claude/settings.json")]
    public async Task Mcp_or_settings_only_repository_lists_the_file_and_asks_nothing(string file)
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [file] = "{}" });

        var result = await AddAsync(repo.Root, "y\ny\n");

        Assert.Equal(0, result.Exit);
        Assert.Contains(file, result.Out);
        Assert.DoesNotContain("[y/N]", result.Out);
        Assert.Equal(RepoAssets.None, SavedRepoAssets());
    }

    [Fact]
    public async Task Skills_without_rules_asks_nothing()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".claude/commands/go.md"] = "go" });

        var result = await AddAsync(repo.Root, "y\ny\n");

        Assert.DoesNotContain("[y/N]", result.Out);
        Assert.Equal(RepoAssets.None, SavedRepoAssets());
    }

    [Fact]
    public async Task No_assets_asks_nothing_and_saves_none()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });

        var result = await AddAsync(repo.Root, "y\ny\n");

        Assert.Equal(0, result.Exit);
        Assert.DoesNotContain("[y/N]", result.Out);
        Assert.DoesNotContain(RepoAssets.PromptInjectionWarning, result.Out);
        Assert.Equal(RepoAssets.None, SavedRepoAssets());
    }

    [Fact]
    public async Task With_yes_the_auto_setup_turns_the_rules_on_and_keeps_skills_off_with_or_without_detect()
    {
        using var repo = await TestRepo.CreateAsync(AllGroups);

        var plain = await AddAsync(repo.Root, "y\ny\n", true, "--yes");
        Assert.Equal(0, plain.Exit);
        Assert.DoesNotContain("[y/N]", plain.Out);
        Assert.Contains("Undo with 'autopilot project setup demo --undo'", plain.Out);
        Assert.Equal(RepoAssets.Rules, SavedRepoAssets()); // ADR 0105: nobody was asked, so the auto setup decides

        Assert.Equal(0, (await RunRemoveAsync()).Exit);
        var detected = await AddAsync(repo.Root, "y\ny\n", true, "--detect", "--yes");
        Assert.Equal(0, detected.Exit);
        Assert.DoesNotContain("[y/N]", detected.Out);
        Assert.Equal(RepoAssets.Rules, SavedRepoAssets());
    }

    [Fact]
    public async Task Non_interactive_input_asks_nothing_and_leaves_the_rules_to_the_auto_setup()
    {
        using var repo = await TestRepo.CreateAsync(AllGroups);

        var result = await AddAsync(repo.Root, "y\ny\n", interactive: false);

        Assert.Equal(0, result.Exit);
        Assert.DoesNotContain("[y/N]", result.Out);
        Assert.Contains("CLAUDE.md", result.Out);
        Assert.Equal(RepoAssets.Rules, SavedRepoAssets());
    }

    [Fact]
    public async Task With_detect_the_question_follows_the_add_confirmation()
    {
        using var repo = await TestRepo.CreateAsync(AllGroups);
        var before = RepoFiles(repo.Root);

        var result = await AddAsync(repo.Root, "y\ny\ny\n", true, "--detect");

        Assert.Equal(0, result.Exit);
        Assert.True(result.Out.IndexOf("Add this project?", StringComparison.Ordinal) < result.Out.IndexOf(RulesQuestion, StringComparison.Ordinal));
        Assert.Contains(RepoAssets.PromptInjectionWarning, result.Out);
        Assert.Equal(RepoAssets.RulesAndSkills, SavedRepoAssets());
        Assert.Equal(before, RepoFiles(repo.Root));
    }

    private async Task<(int Exit, string Out, string Err)> RunRemoveAsync()
    {
        var output = new StringWriter();
        var exit = await CliApp.RunAsync(["project", "remove", "demo", "--delete-data", "--yes", "--workspace", WorkspacePath], new CliContext(TextReader.Null, output, new StringWriter()) { DoctorChecksTools = false });
        return (exit, output.ToString(), string.Empty);
    }

    [Fact]
    public async Task Declining_the_groups_and_choosing_single_files_saves_only_those_files()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            ["CLAUDE.md"] = "process notes",
            [".claude/rules/style.md"] = "four spaces",
            [".mcp.json"] = "{}",
        });

        // Rules group: no. Choose single files: yes. Files are asked in path order: .claude/rules/style.md, CLAUDE.md.
        var result = await AddAsync(repo.Root, "n\ny\ny\nn\n");

        Assert.Equal(0, result.Exit);
        Assert.Contains("No project rule reaches the agent until you select one.", result.Out);
        Assert.Contains(".claude/rules/style.md (", result.Out);
        Assert.DoesNotContain(".mcp.json (", result.Out);
        var config = ConfigLoader.LoadFile(SettingsPath);
        Assert.Equal(RepoAssets.None, config.RepoAssets);
        Assert.Equal([".claude/rules/style.md"], config.RepoAssetFiles);
    }
}
