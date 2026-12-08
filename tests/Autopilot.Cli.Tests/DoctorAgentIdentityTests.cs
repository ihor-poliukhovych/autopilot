using Autopilot.Cli.Commands;
using Autopilot.Core.Config;

namespace Autopilot.Cli.Tests;

/// <summary>Doctor warns when the agent's commits would use the placeholder author and the project pushes somewhere (#890).</summary>
public sealed class DoctorAgentIdentityTests
{
    private static Func<string, string, CancellationToken, Task<string?>> Git(params (string Key, string Value)[] values) =>
        (_, key, _) => Task.FromResult<string?>(values.FirstOrDefault(v => v.Key == key).Value);

    private static Task<CheckResult> CheckAsync(AutopilotConfig config, Func<string, string, CancellationToken, Task<string?>> git, bool repoRoot = true) =>
        DoctorCommand.AgentIdentityCheckAsync("repo", config, repoRoot, git, CancellationToken.None);

    [Fact]
    public async Task The_placeholder_with_a_remote_is_a_warning_that_offers_the_repository_author()
    {
        var check = await CheckAsync(new AutopilotConfig(), Git(("remote.origin.url", "https://example.com/team/app.git"), ("user.name", "Team Bot"), ("user.email", "bot@example.com")));

        Assert.Equal(CheckStatus.Warn, check.Status);
        Assert.Equal(DoctorCommand.AgentIdentityCheckName, check.Name);
        Assert.Contains("autopilot@localhost", check.Detail, StringComparison.Ordinal);
        Assert.Contains("Team Bot <bot@example.com>", check.Fix, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_placeholder_set_in_the_config_with_a_remote_is_a_warning_without_a_repository_author()
    {
        var config = new AutopilotConfig { Identity = new IdentityConfig() };

        var check = await CheckAsync(config, Git(("remote.origin.url", "https://example.com/team/app.git")));

        Assert.Equal(CheckStatus.Warn, check.Status);
        Assert.Contains("identity.email", check.Fix, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_placeholder_in_a_repository_without_a_remote_is_fine()
    {
        var check = await CheckAsync(new AutopilotConfig(), Git());

        Assert.Equal(CheckStatus.Ok, check.Status);
    }

    [Fact]
    public async Task A_chosen_author_is_fine_even_with_a_remote()
    {
        var config = new AutopilotConfig { Identity = new IdentityConfig { Name = "Team Bot", Email = "bot@example.com" } };

        var check = await CheckAsync(config, Git(("remote.origin.url", "https://example.com/team/app.git")));

        Assert.Equal(CheckStatus.Ok, check.Status);
        Assert.Contains("Team Bot <bot@example.com>", check.Detail, StringComparison.Ordinal);
    }
}
