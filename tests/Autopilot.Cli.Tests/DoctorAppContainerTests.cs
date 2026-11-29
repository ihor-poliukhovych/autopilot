using Autopilot.Core.Config;
using Autopilot.Core.Process;

namespace Autopilot.Cli.Tests;

/// <summary><c>autopilot doctor</c> with an injected app container detector.</summary>
public sealed class DoctorAppContainerTests
{
    private static async Task<(int Exit, string Out)> DoctorAsync(TestRepo repo, bool redirected)
    {
        var context = new CliContext(TextReader.Null, new StringWriter(), new StringWriter())
        {
            DoctorChecksTools = false,
            WorktreeRoot = repo.WorktreeRoot,
            AppContainerDetector = () => redirected,
        };
        var exit = await CliApp.RunAsync(["doctor", "--skip-build", "--project", repo.Root], context);
        return (exit, context.Out.ToString()!);
    }

    private static async Task<TestRepo> SetUpRepoAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/App.cs"] = "class App { }\n" });
        Assert.Equal(0, await CliApp.RunAsync(["init", "--project", repo.Root], new CliContext(TextReader.Null, new StringWriter(), new StringWriter())));
        var config = ConfigLoader.Load(repo.Root);
        ConfigLoader.Save(config with { Commands = new CommandsConfig { Build = "echo built", Test = "echo tested" } }, repo.Root);
        return repo;
    }

    [Fact]
    public async Task Doctor_warns_inside_an_app_container_and_still_passes()
    {
        using var repo = await SetUpRepoAsync();

        var (exit, output) = await DoctorAsync(repo, redirected: true);

        Assert.Equal(0, exit);
        Assert.Contains($"WARN  {AppContainer.CheckName}: {AppContainer.WarningDetail}", output, StringComparison.Ordinal);
        Assert.Contains($"Fix: {AppContainer.WarningFix}", output, StringComparison.Ordinal);
        Assert.Contains("WARN  app container:", output, StringComparison.Ordinal);
        Assert.Contains("builds and git in pool worktrees may fail", output, StringComparison.Ordinal);
        Assert.Contains("normal terminal or a scheduled task", output, StringComparison.Ordinal);
        Assert.Contains("All checks passed.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Doctor_prints_ok_without_redirection()
    {
        using var repo = await SetUpRepoAsync();

        var (exit, output) = await DoctorAsync(repo, redirected: false);

        Assert.Equal(0, exit);
        Assert.Contains("OK    app container:", output, StringComparison.Ordinal);
        Assert.DoesNotContain("WARN  app container", output, StringComparison.Ordinal);
        Assert.DoesNotContain(AppContainer.WarningFix, output, StringComparison.Ordinal);
    }
}
