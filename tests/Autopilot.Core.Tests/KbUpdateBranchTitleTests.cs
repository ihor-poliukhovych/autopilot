using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;

namespace Autopilot.Core.Tests;

/// <summary>
/// The knowledge base pull request is titled the way the pipeline titles its own pull requests: a conventional commit
/// header in a project that uses them, so a repository that checks pull request titles accepts it.
/// </summary>
public sealed class KbUpdateBranchTitleTests
{
    private static string Title(string style) =>
        new KbUpdateBranch(Path.GetTempPath(), Path.GetTempPath(), new AutopilotConfig { CommitStyle = style }, null).PullRequestTitle;

    [Fact]
    public void A_conventional_project_gets_a_conventional_title()
    {
        Assert.Equal("docs(kb): knowledge base updates", Title(CommitStyles.Conventional));
    }

    [Fact]
    public void An_id_conventional_project_gets_no_id_on_the_knowledge_base_title()
    {
        Assert.Equal("docs(kb): knowledge base updates", Title(CommitStyles.IdConventional));
    }

    [Fact]
    public void A_plain_project_keeps_the_title_template()
    {
        Assert.Equal("[autopilot] Knowledge base updates", Title(CommitStyles.Plain));
    }
}
