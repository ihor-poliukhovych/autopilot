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

    [Fact]
    public async Task Doctor_warns_when_the_intake_is_on_the_remote_is_github_and_the_publisher_is_local()
    {
        var run = Run("https://github.com/acme/widgets.git", Ok(string.Empty));
        var intake = new IntakeConfig { Github = new GithubIntakeConfig { Enabled = true } };
        var closeOnly = new IntakeConfig { Github = new GithubIntakeConfig { CloseOnMerge = true } };

        var warned = await DoctorCommand.LocalPublisherOnGitHubCheckAsync("C:/work", new AutopilotConfig { Intake = intake }, run, default);
        var warnedClose = await DoctorCommand.LocalPublisherOnGitHubCheckAsync("C:/work", new AutopilotConfig { Intake = closeOnly }, run, default);
        var github = await DoctorCommand.LocalPublisherOnGitHubCheckAsync("C:/work", Config() with { Intake = intake }, run, default);
        var off = await DoctorCommand.LocalPublisherOnGitHubCheckAsync("C:/work", new AutopilotConfig(), run, default);
        var azure = await DoctorCommand.LocalPublisherOnGitHubCheckAsync("C:/work", new AutopilotConfig { Intake = intake }, Run("https://dev.azure.com/o/p/_git/r", Ok(string.Empty)), default);

        Assert.Equal(CheckStatus.Warn, warned!.Status);
        Assert.Contains("local", warned.Detail, StringComparison.Ordinal);
        Assert.Equal(CheckStatus.Warn, warnedClose!.Status);
        Assert.Null(github);
        Assert.Null(off);
        Assert.Null(azure);
    }

    [Fact]
    public void The_github_publisher_type_is_a_known_type()
    {
        Assert.Contains("github", ConfigLoader.KnownPublisherTypes);
    }
}
