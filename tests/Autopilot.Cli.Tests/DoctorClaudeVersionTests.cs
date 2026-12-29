using Autopilot.Cli.Commands;
using Autopilot.Core.Evals;

namespace Autopilot.Cli.Tests;

/// <summary>Doctor warns when the installed Claude Code is outside the range Autopilot has contract tests for.</summary>
public sealed class DoctorClaudeVersionTests
{
    private static CheckResult Claude(string detail, CheckStatus status = CheckStatus.Ok) => new(status, "claude", detail);

    [Fact]
    public void An_api_runner_without_its_key_variable_fails_and_never_shows_a_value()
    {
        var config = new Autopilot.Core.Config.AutopilotConfig
        {
            ApiKeyVariable = "MY_KEY",
            Roles = new Autopilot.Core.Config.RolesConfig { Implementer = Autopilot.Core.Config.RoleConfig.ImplementerDefault with { Runner = "api" } },
        };

        var missing = DoctorCommand.RunnerCheck(config, _ => null);
        var present = DoctorCommand.RunnerCheck(config, name => name == "MY_KEY" ? "sk-test-not-a-real-key-123" : null);

        Assert.Equal(CheckStatus.Fail, missing!.Status);
        Assert.Contains("MY_KEY", missing.Detail, StringComparison.Ordinal);
        Assert.Equal(CheckStatus.Ok, present!.Status);
        Assert.DoesNotContain("sk-test", present.Detail, StringComparison.Ordinal);
        Assert.Null(DoctorCommand.RunnerCheck(new Autopilot.Core.Config.AutopilotConfig(), _ => null));
    }

    [Fact]
    public void A_newer_version_than_the_newest_tested_one_warns_and_names_both()
    {
        var check = DoctorCommand.ClaudeVersionCheck(Claude("99.0.0 (Claude Code)"));

        Assert.NotNull(check);
        Assert.Equal(CheckStatus.Warn, check.Status);
        Assert.Equal(DoctorCommand.ClaudeVersionCheckName, check.Name);
        Assert.Contains("99.0.0", check.Detail, StringComparison.Ordinal);
        Assert.Contains(TestedClaudeCode.Newest, check.Detail, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(check.Fix));
    }

    [Fact]
    public void An_older_version_than_the_oldest_tested_one_warns()
    {
        var check = DoctorCommand.ClaudeVersionCheck(Claude("1.0.0 (Claude Code)"));

        Assert.NotNull(check);
        Assert.Equal(CheckStatus.Warn, check.Status);
        Assert.Contains(TestedClaudeCode.Oldest, check.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_version_before_2_1_295_says_a_failed_hook_does_not_block_and_a_newer_one_does_not()
    {
        var check = DoctorCommand.ClaudeVersionCheck(Claude("2.1.294 (Claude Code)"));

        Assert.NotNull(check);
        Assert.Equal(CheckStatus.Warn, check.Status);
        Assert.Contains("does not block the tool call", check.Detail, StringComparison.Ordinal);
        Assert.Contains(TestedClaudeCode.OnFailureSince, check.Detail, StringComparison.Ordinal);

        // 2.1.300 is older than the oldest tested version but has onFailure: the line is the plain version warning.
        var newer = DoctorCommand.ClaudeVersionCheck(Claude("2.1.300 (Claude Code)"));
        Assert.NotNull(newer);
        Assert.DoesNotContain("does not block", newer.Detail, StringComparison.Ordinal);
        Assert.True(Version.Parse(TestedClaudeCode.Oldest) > Version.Parse(TestedClaudeCode.OnFailureSince));
    }

    [Fact]
    public void A_tested_version_gives_no_warning()
    {
        Assert.Null(DoctorCommand.ClaudeVersionCheck(Claude($"{TestedClaudeCode.Oldest} (Claude Code)")));
        Assert.Null(DoctorCommand.ClaudeVersionCheck(Claude($"{TestedClaudeCode.Newest} (Claude Code)")));
    }

    [Fact]
    public void A_failed_check_or_text_without_a_version_gives_no_extra_warning()
    {
        Assert.Null(DoctorCommand.ClaudeVersionCheck(Claude("'claude --version' did not run", CheckStatus.Fail)));
        Assert.Null(DoctorCommand.ClaudeVersionCheck(Claude("installed")));
    }
}
