using Autopilot.Cli.Commands;
using Autopilot.Core.Config;
using Autopilot.Core.Process;

namespace Autopilot.Cli.Tests;

/// <summary>The doctor lines of modules.publisher "github", with a fake git and gh.</summary>
public sealed class DoctorGitHubPublisherTests
{
    private static ProcessResult Ok(string output) => new(0, output, string.Empty, output, false, TimeSpan.Zero);

    private static ProcessResult Failed(int code, string error) => new(code, string.Empty, error, error, false, TimeSpan.Zero);

    private static Autopilot.Core.Intake.GhProcessRun Run(string remote, ProcessResult auth) =>
        (file, args, _, _, _, _) => Task.FromResult(file == "git" ? (remote.Length == 0 ? Failed(2, "no such remote") : Ok(remote)) : auth);

    private static AutopilotConfig Config() => new() { Modules = new ModulesConfig { Publisher = new ModuleConfig { Type = "github" } } };

    [Fact]
    public async Task A_github_remote_and_a_signed_in_gh_are_ok()
    {
        var results = await DoctorCommand.GitHubPublisherChecksAsync("C:/work", Config(), Run("https://github.com/acme/widgets.git", Ok("Logged in")), default);

        Assert.All(results, r => Assert.Equal(CheckStatus.Ok, r.Status));
        Assert.Contains("acme/widgets", results[0].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_remote_that_is_not_github_fails()
    {
        var results = await DoctorCommand.GitHubPublisherChecksAsync("C:/work", Config(), Run("https://dev.azure.com/o/p/_git/r", Ok(string.Empty)), default);

        Assert.Equal(CheckStatus.Fail, results[0].Status);
    }

    [Fact]
    public async Task A_gh_that_is_not_signed_in_or_not_installed_fails_with_a_fix()
    {
        var signedOut = await DoctorCommand.GitHubPublisherChecksAsync("C:/work", Config(), Run("git@github.com:acme/widgets.git", Failed(1, "You are not logged in")), default);
        var missing = await DoctorCommand.GitHubPublisherChecksAsync("C:/work", Config(), Run("git@github.com:acme/widgets.git", Failed(-1, "Could not start gh")), default);

        Assert.Equal(CheckStatus.Fail, signedOut[1].Status);
        Assert.Contains("gh auth login", signedOut[1].Fix, StringComparison.Ordinal);
        Assert.Contains("could not be started", missing[1].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_runner_the_check_is_skipped()
    {
        var results = await DoctorCommand.GitHubPublisherChecksAsync("C:/work", Config(), null, default);

        Assert.Equal(CheckStatus.Skip, Assert.Single(results).Status);
    }

    private static async Task<IReadOnlyList<CheckResult>> DoctorAsync(string publisher, bool intake, string remote)
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/App.cs"] = "class App { }\n" });
        Assert.Equal(0, await CliApp.RunAsync(["init", "--project", repo.Root], new CliContext(TextReader.Null, new StringWriter(), new StringWriter())));
        ConfigLoader.Save(ConfigLoader.Load(repo.Root) with
        {
            Commands = new CommandsConfig { Build = "echo built", Test = "echo tested" },
            Modules = new ModulesConfig { Publisher = new ModuleConfig { Type = publisher } },
            Intake = new IntakeConfig { Github = new GithubIntakeConfig { Enabled = intake, Repository = "acme/widgets" } },
        }, repo.Root);
        var options = new DoctorOptions
        {
            SkipBuild = true,
            CheckTools = false,
            WorktreeRoot = repo.WorktreeRoot,
            AppContainerDetector = () => false,
            GitConfigReader = (_, _, _) => Task.FromResult<string?>("true"),
            GitHubRun = Run(remote, Ok("Logged in")),
        };
        return await DoctorCommand.RunChecksAsync(repo.Root, options, new StringWriter(), CancellationToken.None);
    }

    [Fact]
    public async Task Doctor_warns_when_the_github_intake_is_on_the_remote_is_github_and_the_publisher_is_local()
    {
        var warning = Assert.Single(await DoctorAsync("local", intake: true, "https://github.com/acme/widgets.git"), r => r.Name == Autopilot.Core.PullRequests.LocalDraftAdvice.CheckName);
        Assert.Equal(CheckStatus.Warn, warning.Status);
        Assert.Contains("stays a local branch", warning.Detail, StringComparison.Ordinal);

        Assert.DoesNotContain(await DoctorAsync("github", intake: true, "https://github.com/acme/widgets.git"), r => r.Name == Autopilot.Core.PullRequests.LocalDraftAdvice.CheckName);
        Assert.DoesNotContain(await DoctorAsync("local", intake: false, "https://github.com/acme/widgets.git"), r => r.Name == Autopilot.Core.PullRequests.LocalDraftAdvice.CheckName);
        Assert.DoesNotContain(await DoctorAsync("local", intake: true, "https://dev.azure.com/o/p/_git/r"), r => r.Name == Autopilot.Core.PullRequests.LocalDraftAdvice.CheckName);
    }

    [Fact]
    public void The_github_publisher_type_is_a_known_type()
    {
        Assert.Contains("github", ConfigLoader.KnownPublisherTypes);
    }
}
