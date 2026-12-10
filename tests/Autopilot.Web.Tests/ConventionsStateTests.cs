using Autopilot.Core.Config;

namespace Autopilot.Web.Tests;

/// <summary>The branch template is preview only, so it does not confirm the conventions; the other two templates do.</summary>
public sealed class ConventionsStateTests
{
    [Fact]
    public void A_branch_template_alone_does_not_confirm_the_conventions()
    {
        var (done, _) = ProjectChecklist.ConventionsState(new AutopilotConfig { BranchTemplate = "task/{id}" });
        Assert.False(done);
    }

    [Fact]
    public void A_commit_or_pull_request_title_template_confirms_the_conventions()
    {
        Assert.True(ProjectChecklist.ConventionsState(new AutopilotConfig { CommitTemplate = "{type}: {subject}" }).Item1);
        Assert.True(ProjectChecklist.ConventionsState(new AutopilotConfig { PrTitleTemplate = "{title} #{id}" }).Item1);
    }

    [Fact]
    public void The_naming_part_for_the_branch_says_when_it_is_applied()
    {
        var view = NamingViews.Build(null, "task/{id}", null, null);
        Assert.Contains("only placeholder", view.Parts[0].Label, StringComparison.Ordinal);
    }
}
