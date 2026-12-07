using Autopilot.Core.Analysis;
using Autopilot.Core.Config;
using Autopilot.Core.Onboarding;

namespace Autopilot.Core.Tests;

/// <summary>Task 840: the evidence text, the templates and the recommended repository assets choice.</summary>
public sealed class RepositorySetupTests
{
    private static DetectedNaming Naming(params string[] commits) =>
        RepositorySetup.Naming(ConventionDetector.Detect(new ConventionInput([], commits, null, [])));

    [Fact]
    public void Evidence_counts_the_matching_commits()
    {
        var finding = new ConventionFinding(ConventionDetector.CommitConventional, 0.8, [], 0.82, 41, 50);

        Assert.Equal("41 of 50 commits look like feat(scope): …", RepositorySetup.Evidence(finding, "commits"));
    }

    [Fact]
    public void A_conventional_history_gives_the_commit_template_only()
    {
        var naming = Naming("feat: a", "fix(x): b", "docs: c", "chore: d", "feat: e");

        Assert.Equal("{type}: {subject}", naming.Commit.Template);
        Assert.Equal(5, naming.Commit.Matched);
        Assert.Null(naming.Branch.Template);
        Assert.NotNull(naming.Branch.Reason);
        Assert.Null(naming.PullRequestTitle.Template);
        Assert.True(naming.Any);
    }

    [Fact]
    public void A_plain_history_gives_a_reason_instead_of_a_template()
    {
        var naming = Naming("Add a page", "Change the header", "Fix typo");

        Assert.False(naming.Any);
        Assert.Contains("no clear pattern", naming.Commit.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void No_history_gives_the_detector_note_as_the_reason()
    {
        var naming = Naming();

        Assert.False(naming.Any);
        Assert.Contains("No usable history", naming.Commit.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(new[] { RepoAssetGroup.RulesAndInstructions, RepoAssetGroup.SkillsAndCommands }, RepoAssets.Rules)]
    [InlineData(new[] { RepoAssetGroup.SkillsAndCommands, RepoAssetGroup.McpConfigAndSettings }, RepoAssets.None)]
    [InlineData(new RepoAssetGroup[0], RepoAssets.None)]
    public void Rules_are_recommended_only_when_the_repository_has_rules(RepoAssetGroup[] found, string expected) =>
        Assert.Equal(expected, RepositorySetup.RecommendedRepoAssets(found));
}
