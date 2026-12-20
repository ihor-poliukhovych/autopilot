using Autopilot.Core.Config;
using Autopilot.Core.Intake;
using Autopilot.Core.Pool;
using Autopilot.Core.Process;
using Autopilot.Core.PullRequests;

namespace Autopilot.Web;

/// <summary>The publisher card's note (task 1134): the local-publisher warning, the drafts a saved remote publisher could publish, and the local ones.</summary>
public sealed record PublisherStatus(string? Warning, int PublishableDrafts, int LocalDrafts);

/// <summary>
/// "Check" of the GitHub publisher on the Settings page (ADR 0197): the same two checks as <c>autopilot doctor</c>, the remote is a
/// GitHub repository and <c>gh auth status</c> succeeds. Reads only; it pushes and opens nothing.
/// </summary>
public sealed class GitHubPublisherOperations(GhProcessRun? run = null)
{
    /// <summary>
    /// Task 1134: what the publisher card says about drafts. <c>Warning</c> is set when the GitHub intake is on, the remote is GitHub and the
    /// publisher is local; <c>WaitingDrafts</c> counts the local drafts a remote publisher could publish (the card then offers the click).
    /// Reads only.
    /// </summary>
    public async Task<PublisherStatus> StatusAsync(ProjectScope scope, CancellationToken ct)
    {
        var config = ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder);
        string? warning = null;
        if (LocalPublisherWarning.IntakeNeedsPullRequests(config))
        {
            var url = await (run ?? ProcessRunner.RunAsync)("git", ["remote", "get-url", config.Remote], scope.Project.RepositoryFolder, TimeSpan.FromSeconds(30), null, ct).ConfigureAwait(false);
            warning = url.Succeeded ? LocalPublisherWarning.For(config, config.Remote, url.StandardOutput) : null;
        }

        var waiting = Drafts(scope, config).Waiting().Count;
        return new PublisherStatus(warning, LocalPublisherWarning.PublisherPushes(config) ? waiting : 0, waiting);
    }

    /// <summary>The one draft-publishing service of a project: tasks merged into an integration branch are never waiting drafts.</summary>
    public static DraftPublishing Drafts(ProjectScope scope, AutopilotConfig config)
    {
        var repo = scope.Project.RepositoryFolder;
        var integrated = IntegrationService.IntegratedTaskIds(scope.Workspace, scope.Project.Key, new Autopilot.Core.Git.GitClient(repo), config, Autopilot.Core.Git.GitClient.DefaultWorktreeRoot(repo));
        return new DraftPublishing(repo, scope.DataFolder, config, scope.Runs, scope.Workspace, scope.Project.Key, scope.LocalTasks, null, integrated);
    }

    public async Task<IReadOnlyList<CheckLine>> CheckAsync(ProjectScope scope, CancellationToken ct)
    {
        var config = ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder);
        var lines = await GitHubPublisherChecks.RunAsync(scope.Project.RepositoryFolder, config.Remote, run ?? ProcessRunner.RunAsync, ct).ConfigureAwait(false);
        return [.. lines.Select(l => new CheckLine(l.Ok ? CheckLine.Ok : CheckLine.Fail, l.Name, l.Detail, l.Fix))];
    }
}
