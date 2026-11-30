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
        Assert.Contains("branchTemplate", result.Detail, StringComparison.Ordinal);
        Assert.Contains("commitTemplate", result.Detail, StringComparison.Ordinal);
        Assert.Contains("prTitleTemplate", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void All_three_templates_set_is_ok()
    {
        var config = new AutopilotConfig
        {
            BranchTemplate = "feature/{id}-{slug}",
            CommitTemplate = "{type}: {title} #{id}",
            PrTitleTemplate = "{title} #{id}",
        };

        var result = DoctorCommand.NamingCheck(config);

        Assert.Equal(CheckStatus.Ok, result.Status);
    }
}
