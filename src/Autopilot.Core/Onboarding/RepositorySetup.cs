using Autopilot.Core.Analysis;
using Autopilot.Core.Config;

namespace Autopilot.Core.Onboarding;

/// <summary>
/// One naming template read from the history: the template with its evidence, or null with the reason why none is offered.
/// </summary>
public sealed record DetectedTemplate(
    string? Template,
    string? Evidence,
    string? Reason,
    int? Matched = null,
    int? Total = null,
    IReadOnlyList<string>? Examples = null);

/// <summary>The three naming templates "Set up from the repository" offers.</summary>
public sealed record DetectedNaming(DetectedTemplate Branch, DetectedTemplate Commit, DetectedTemplate PullRequestTitle)
{
    public bool Any => Branch.Template is not null || Commit.Template is not null || PullRequestTitle.Template is not null;
}

/// <summary>Pure helpers of the one-step setup of an existing project: evidence text, templates and the recommended asset choice.</summary>
public static class RepositorySetup
{
    /// <summary>The templates as <see cref="ProjectProposal.WithConventions"/> maps them, each with its evidence.</summary>
    public static DetectedNaming Naming(ConventionProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        var mapped = ProjectProposal.WithConventions(new AutopilotConfig(), proposal);
        return new DetectedNaming(
            Template(proposal, mapped.BranchTemplate, proposal.BranchPattern, "branches", "No branch pattern with a task number was found on the remote."),
            Template(proposal, mapped.CommitTemplate, proposal.CommitPattern, "commits", NoPattern(proposal.CommitPattern, "commits")),
            Template(proposal, mapped.PrTitleTemplate, proposal.PullRequestTitlePattern, "pull request titles", "Pull request titles are not read from the git history."));
    }

    /// <summary>Written like "41 of 50 commits look like feat(scope): …".</summary>
    public static string Evidence(ConventionFinding finding, string what)
    {
        ArgumentNullException.ThrowIfNull(finding);
        var shape = finding.Value switch
        {
            ConventionDetector.CommitConventional => "feat(scope): …",
            ConventionDetector.CommitIdSubject => "#12 subject",
            _ => finding.Value,
        };
        return $"{finding.Matched ?? 0} of {finding.Total ?? 0} {what} look like {shape}";
    }

    /// <summary>
    /// "Rules only" when the repository has rules or instruction files, otherwise "keep them off". Skills are never
    /// recommended, and nothing is saved until a person confirms.
    /// </summary>
    public static string RecommendedRepoAssets(IEnumerable<RepoAssetGroup> found)
    {
        ArgumentNullException.ThrowIfNull(found);
        return found.Contains(RepoAssetGroup.RulesAndInstructions) ? RepoAssets.Rules : RepoAssets.None;
    }

    private static DetectedTemplate Template(ConventionProposal proposal, string? template, ConventionFinding finding, string what, string noTemplate)
    {
        if (template is null)
        {
            return new DetectedTemplate(null, null, proposal.HasHistory ? noTemplate : proposal.Note);
        }

        return new DetectedTemplate(template, Evidence(finding, what), null, finding.Matched, finding.Total, finding.Examples);
    }

    private static string NoPattern(ConventionFinding finding, string what) =>
        finding.Value == ConventionDetector.DefaultCommitPattern && finding.Total is > 0
            ? $"The history follows no clear pattern ({finding.Matched} of {finding.Total} {what} are plain text)."
            : $"No pattern was found in the {what}.";
}
