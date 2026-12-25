using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;

namespace Autopilot.Cli.Commands;

/// <summary>
/// ADR 0227: the intake schedule run also puts published tasks whose open pull request conflicts with the base branch back in the
/// pool, so a task is rebuilt when no pool run is alive. Read only on GitHub; a failure is ignored. The tasks it adds are seen by
/// <see cref="IntakePoolAutoStart"/>, which starts a pool run for them (ADR 0204).
/// </summary>
internal static class IntakeConflictCheck
{
    public static async Task RunAsync(ProjectTarget target, AutopilotConfig config, PoolStateStore state, PoolService pool, TimeProvider clock, CancellationToken ct)
    {
        try
        {
            if (target.LocalTasks is not { } tasks)
            {
                return;
            }

            var (project, workspace) = target.RequireRegistered();
            var source = await GhTaskPullRequests.ForRepositoryAsync(target.RepoRoot, config.Remote, ct).ConfigureAwait(false);
            if (source is null)
            {
                return;
            }

            var repoRoot = await GitClient.FindRepositoryRootAsync(target.RepoRoot, ct).ConfigureAwait(false);
            if (repoRoot is null)
            {
                return;
            }

            var git = new GitClient(repoRoot);
            var head = await git.TryGetCommitAsync($"{config.Remote}/{config.BaseBranch}", ct).ConfigureAwait(false)
                ?? await git.TryGetCommitAsync(config.BaseBranch, ct).ConfigureAwait(false);
            var now = clock.GetUtcNow();
            await new PoolConflictRequeue(tasks, new RunStore(workspace, project.Key), state, pool, new PoolRunEventStore(workspace, project.Key),
                new ConflictRequeueStore(workspace, project.Key), source, config.BaseBranch, config, null,
                id => Autopilot.Core.Local.ProjectPaths.RunFolder(target.RepoRoot, id, target.DataFolder),
                new Autopilot.Core.Pool.PushedHeadStore(workspace, project.Key))
                .RunAsync($"intake-{now:yyyyMMddHHmmss}", head, now, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A failed look must not fail the intake.
        }
    }
}
