using Autopilot.Cli.Commands;
using Autopilot.Core.Evals;

namespace Autopilot.Cli.Tests;

/// <summary>Doctor warns when the installed Claude Code is outside the range Autopilot has contract tests for.</summary>
public sealed class DoctorClaudeVersionTests
{
    private static CheckResult Claude(string detail, CheckStatus status = CheckStatus.Ok) => new(status, "claude", detail);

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
