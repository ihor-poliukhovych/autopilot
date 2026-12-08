using Autopilot.Cli.Commands;
using Autopilot.Core.Config;

namespace Autopilot.Cli.Tests;

/// <summary>The naming check must not report "ok" for templates nobody verified against the repository.</summary>
public sealed class DoctorNamingCheckTests
{
    [Fact]
    public void Default_templates_are_a_warning_that_names_the_defaulted_settings()
    {
        var result = DoctorCommand.NamingCheck(new AutopilotConfig());

        Assert.Equal(CheckStatus.Warn, result.Status);
        Assert.DoesNotContain("branchTemplate", result.Detail, StringComparison.Ordinal);
        Assert.Contains("commitTemplate", result.Detail, StringComparison.Ordinal);
        Assert.Contains("prTitleTemplate", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Commit_and_title_templates_set_is_ok_and_shown_as_applied()
    {
        var config = new AutopilotConfig { CommitTemplate = "{type}: {title} #{id}", PrTitleTemplate = "{title} #{id}" };

        var result = DoctorCommand.NamingCheck(config);

        Assert.Equal(CheckStatus.Ok, result.Status);
        Assert.Contains("branch \"autopilot/42\"", result.Detail, StringComparison.Ordinal);
        Assert.Contains("pull request title \"Add retry to the upload client #42\"", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_branch_template_is_reported_as_preview_only_and_the_real_branch_is_shown()
    {
        var config = new AutopilotConfig
        {
            BranchTemplate = "feature/{id}-{slug}",
            CommitTemplate = "{type}: {title} #{id}",
            PrTitleTemplate = "{title} #{id}",
        };

        var result = DoctorCommand.NamingCheck(config);

        Assert.Equal(CheckStatus.Warn, result.Status);
        Assert.Contains("preview only", result.Detail, StringComparison.Ordinal);
        Assert.Contains("branch \"autopilot/42\"", result.Detail, StringComparison.Ordinal);
        Assert.Contains("feature/42-add-retry-to-the-upload-client", result.Detail, StringComparison.Ordinal);
    }
}
