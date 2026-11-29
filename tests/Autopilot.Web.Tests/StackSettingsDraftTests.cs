using Autopilot.Core.Config;

namespace Autopilot.Web.Tests;

/// <summary>The wizard and the settings page show and save the stack-derived allow-lists and test file patterns.</summary>
public sealed class StackSettingsDraftTests
{
    private static string Js(string file)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot", "js", file));
    }

    // #333
    [Fact]
    public void Allowed_commands_go_through_the_draft_and_back()
    {
        var config = new AutopilotConfig();
        var draft = ProjectDraft.FromConfig(config, "web", "Web", "C:/code/web", "local");
        Assert.Equal(RoleConfig.ImplementerDefault.AllowedCommands, draft.Implementer.AllowedCommands);

        var saved = (draft with { Implementer = draft.Implementer with { AllowedCommands = ["npm run", " npm ci ", "", "git diff"] } }).ApplyTo(config);

        Assert.Equal(["npm run", "npm ci", "git diff"], saved.Roles.Implementer.AllowedCommands);
        Assert.Equal(config.Roles.Reviewer.AllowedCommands, saved.Roles.Reviewer.AllowedCommands);
    }

    [Fact]
    public void A_draft_without_allowed_commands_keeps_the_saved_ones()
    {
        var config = new AutopilotConfig { Roles = new RolesConfig { Implementer = RoleConfig.ImplementerDefault with { AllowedCommands = ["pnpm run"] } } };

        var saved = new ProjectDraft { Key = "web", BuildCommand = "b", TestCommand = "t" }.ApplyTo(config);

        Assert.Equal(["pnpm run"], saved.Roles.Implementer.AllowedCommands);
        Assert.Equal(config.Gate.TestPaths, saved.Gate.TestPaths);
    }

    [Fact]
    public void The_agent_step_shows_the_allowed_commands_with_the_detected_evidence() =>
        Assert.Contains("allowedCommands", Js("setupform.js"), StringComparison.Ordinal);

    // #334
    [Fact]
    public void Test_file_patterns_go_through_the_draft_and_the_paths_step_shows_them()
    {
        var config = new AutopilotConfig();
        var draft = ProjectDraft.FromConfig(config, "web", "Web", "C:/code/web", "local");
        Assert.Equal(config.Gate.TestPaths, draft.TestPaths);

        var saved = (draft with { TestPaths = ["**/*.spec.ts", "**/*.test.tsx"] }).ApplyTo(config);

        Assert.Equal(["**/*.spec.ts", "**/*.test.tsx"], saved.Gate.TestPaths);
        var form = Js("setupform.js");
        Assert.Contains("lines(draft, 'testPaths'", form, StringComparison.Ordinal);
        Assert.Contains("analysis.testPaths", form, StringComparison.Ordinal);
    }
}
