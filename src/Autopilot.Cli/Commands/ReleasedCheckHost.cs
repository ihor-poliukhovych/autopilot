using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;

namespace Autopilot.Cli.Commands;

/// <summary>
/// Runs the built-in released check (ADR 0110, section 4) for a project: no agent run. <c>schedule tick</c> calls it on every
/// tick and <c>pool integration merge</c> right after the final merge. A project whose tasks live in a tracker has nothing to check.
/// </summary>
internal static class ReleasedCheckHost
{
    /// <summary>Runs the check and prints one line when it closed tasks. A failure is a warning on the error stream, never a failed command.</summary>
    public static async Task RunAsync(CliContext context, ProjectTarget target, bool force, CancellationToken ct)
    {
        try
        {
            var result = await CheckAsync(target, force, ct).ConfigureAwait(false);
            if (result?.PullRequestNote is { } note)
            {
                await context.Out.WriteLineAsync(note).ConfigureAwait(false);
            }

            if (result?.Line is { } line)
            {
                await context.Out.WriteLineAsync(line).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await context.Error.WriteLineAsync($"Released check skipped: {ex.Message}").ConfigureAwait(false);
        }
    }

    /// <summary>The check for one project, or null when the project keeps no local tasks or is not in a git repository.</summary>
    public static async Task<ReleasedCheckResult?> CheckAsync(ProjectTarget target, bool force, CancellationToken ct)
    {
        var (project, workspace) = target.RequireRegistered();
        if (target.LocalTasks is not { } tasks)
        {
            return null;
        }

        var config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
        var repoRoot = await GitClient.FindRepositoryRootAsync(target.RepoRoot, ct).ConfigureAwait(false);
        if (repoRoot is null)
        {
            return null;
        }

        var git = new GitClient(repoRoot);
        var closer = new MergedTaskCloser(tasks, new Core.Runs.RunStore(workspace, project.Key), new PoolStateStore(workspace, project.Key),
            new PoolService(workspace, project.Key), git, config.BaseBranch, null,
            new Core.Intake.GitHubIssueCloseOnMerge(tasks, new Core.Intake.GhCliIssueCloser()), () => config.Intake.Github,
            () => new IntegrationService(workspace, project.Key, git, config, GitClient.DefaultWorktreeRoot(repoRoot)).Info().FinalPrUrl,
            await GhTaskPullRequests.ForRepositoryAsync(repoRoot, config.Remote, ct).ConfigureAwait(false),
            ReleasedDetailsReader.Resolver(tasks, target.RepoRoot, target.DataFolder, git), config.Remote, config,
            Path.Combine(workspace.ProjectFolder(project.Key), "released-closed-checked.txt"),
            () => new IntegrationService(workspace, project.Key, git, config, GitClient.DefaultWorktreeRoot(repoRoot)).Info() is { Branch: { } b } i ? (b, i.Merges) : null,
            MergedTaskCloser.ReleaseBranchLookup(config, repoRoot));
        var stamp = Path.Combine(workspace.ProjectFolder(project.Key), "released-check.stamp");
        return await new ReleasedCheck(closer, token => git.FetchBranchAsync(config.Remote, config.BaseBranch, token), stamp,
                fetchBranch: (branch, token) => git.FetchBranchAsync(config.Remote, branch, token))
            .RunAsync(force, ct).ConfigureAwait(false);
    }
}
