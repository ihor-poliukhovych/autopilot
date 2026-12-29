using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;

namespace Autopilot.Web;

/// <summary>One open task that is already in the base branch, as the Tasks page lists it before it closes it.</summary>
public sealed record MergedTaskView(int Number, string Title, string Branch);

/// <summary>What "Close tasks that are already merged" would close: the base branch and the tasks.</summary>
public sealed record MergedTasksView(string BaseBranch, IReadOnlyList<MergedTaskView> Tasks);

/// <summary>The Tasks page button that lists the open tasks whose work is in main, then close them on confirmation.</summary>
public sealed class MergedTaskOperations
{
    public async Task<MergedTasksView> PreviewAsync(ProjectScope scope, CancellationToken ct)
    {
        var (closer, baseBranch) = await CloserAsync(scope, ct).ConfigureAwait(false);
        var found = closer is null ? [] : await closer.FindAsync(ct).ConfigureAwait(false);
        return new MergedTasksView(baseBranch, found.Select(t => new MergedTaskView(t.Number, t.Title, t.Branch)).ToList());
    }

    public async Task<int> CloseAsync(ProjectScope scope, CancellationToken ct)
    {
        var (closer, _) = await CloserAsync(scope, ct).ConfigureAwait(false);
        return closer is null ? 0 : await closer.CloseReleasedAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Close task: closes the task and records its merge when its merged pull request is found, through the same
    /// <see cref="MergedTaskCloser"/> as <c>task close</c>. Null when the project cannot look (no local tasks, no repository): the caller closes plainly.
    /// A failed lookup never stops the close.
    /// </summary>
    public async Task<bool?> CloseTaskAsync(ProjectScope scope, int number, CancellationToken ct)
    {
        MergedTaskCloser? closer;
        try
        {
            (closer, _) = await CloserAsync(scope, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }

        if (closer is null)
        {
            return null;
        }

        var result = await closer.CloseWithMergeAsync(number, null, LocalTaskService.DefaultAuthor(), ct).ConfigureAwait(false);
        return result.Changed;
    }

    private static async Task<(MergedTaskCloser? Closer, string BaseBranch)> CloserAsync(ProjectScope scope, CancellationToken ct)
    {
        var config = ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder);
        var root = await GitClient.FindRepositoryRootAsync(scope.Project.RepositoryFolder, ct).ConfigureAwait(false);
        if (scope.LocalTasks is not { } tasks || root is null)
        {
            return (null, config.BaseBranch);
        }

        return (new MergedTaskCloser(tasks, scope.Runs, new PoolStateStore(scope.Workspace, scope.Project.Key), scope.Pool, GitClient.ForConfig(root, config), config.BaseBranch,
            () => scope.Jobs.List().Where(j => j.IsActive).Select(j => j.WorkItemId).ToHashSet(StringComparer.Ordinal),
            new Autopilot.Core.Intake.GitHubIssueCloseOnMerge(tasks, new Autopilot.Core.Intake.GhCliIssueCloser()),
            () => scope.Settings.Read().Config.Intake.Github,
            () => new IntegrationService(scope.Workspace, scope.Project.Key, GitClient.ForConfig(root, config), config, GitClient.DefaultWorktreeRoot(root)).Info().FinalPrUrl,
            await GhTaskPullRequests.ForRepositoryAsync(root, config.Remote, ct).ConfigureAwait(false),
            Autopilot.Core.Tasks.ReleasedDetailsReader.Resolver(tasks, scope.Project.RepositoryFolder, scope.DataFolder, new GitClient(root)), config.Remote, config,
            integration: () => new IntegrationService(scope.Workspace, scope.Project.Key, GitClient.ForConfig(root, config), config, GitClient.DefaultWorktreeRoot(root)).Info() is { Branch: { } b } i ? (b, i.Merges) : null,
            releaseBranch: MergedTaskCloser.ReleaseBranchLookup(config, root)),
            config.BaseBranch);
    }
}
