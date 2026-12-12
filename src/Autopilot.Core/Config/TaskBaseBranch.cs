namespace Autopilot.Core.Config;

/// <summary>
/// The branch a task's code is read, built and published on: the branch of the task's release (the <c>release:</c> label,
/// else the iteration), else the project's base branch. Triage, Build and the publisher all ask here, so they cannot drift apart.
/// </summary>
public static class TaskBaseBranch
{
    /// <summary>The branch of the task's release, or null for a task without a release.</summary>
    public static string? ReleaseBranchOf(ReleasesConfig releases, string repositoryFolder, IEnumerable<string>? labels, string? iteration) =>
        ReleaseCatalog.For(releases, repositoryFolder).BranchOf(labels, iteration);

    /// <summary>The release branch of the task, else <see cref="AutopilotConfig.BaseBranch"/>.</summary>
    public static string Of(AutopilotConfig config, string repositoryFolder, WorkItem item) =>
        ReleaseBranchOf(config.Releases, repositoryFolder, item.Labels, item.Iteration) ?? config.BaseBranch;
}
