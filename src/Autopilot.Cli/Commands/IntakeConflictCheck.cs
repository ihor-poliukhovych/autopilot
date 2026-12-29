using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Intake;
using Autopilot.Core.Pool;
using Autopilot.Core.Process;
using Autopilot.Core.PullRequests;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;

namespace Autopilot.Cli.Commands;

/// <summary>
/// ADR 0227: the intake schedule run also puts published tasks whose open pull request conflicts with the base branch back in the
/// pool, so a task is rebuilt when no pool run is alive. Read only on GitHub; a failure is ignored. The tasks it adds are seen by
/// <see cref="IntakePoolAutoStart"/>, which starts a pool run for them (ADR 0204). It also keeps auto-merge bound to the judged
/// commit (ADR 0289): there it writes to GitHub, by switching auto-merge off.
/// </summary>
internal static class IntakeConflictCheck
{
    private static readonly TimeSpan GhTimeout = TimeSpan.FromSeconds(60);

    public static async Task RunAsync(ProjectTarget target, AutopilotConfig config, PoolStateStore state, PoolService pool, TimeProvider clock, CancellationToken ct,
        GhProcessRun? gh = null, Action<string>? log = null)
    {
        try
        {
            if (target.LocalTasks is not { } tasks)
            {
                return;
            }

            var (project, workspace) = target.RequireRegistered();
            var run = gh ?? ProcessRunner.RunAsync;
            var source = await GhTaskPullRequests.ForRepositoryAsync(target.RepoRoot, config.Remote, ct,
                (args, token) => run("gh", args, target.RepoRoot, GhTimeout, null, token)).ConfigureAwait(false);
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
            var runId = $"intake-{now:yyyyMMddHHmmss}";
            var requeue = new PoolConflictRequeue(tasks, new RunStore(workspace, project.Key), state, pool, new PoolRunEventStore(workspace, project.Key),
                new ConflictRequeueStore(workspace, project.Key), source, config.BaseBranch, config, null,
                id => Autopilot.Core.Local.ProjectPaths.RunFolder(target.RepoRoot, id, target.DataFolder),
                new Autopilot.Core.Pool.PushedHeadStore(workspace, project.Key), log);
            await AutoMergeGuard(target, config, tasks, source, run)
                .RunAroundAsync(runId, () => now, token => requeue.RunAsync(runId, head, now, token), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A failed look must not fail the intake.
        }
    }

    /// <summary>
    /// The conflict update of a pool run (ADR 0241, 0301) with its real parts: the facts of the gate, the task's paths from the stored
    /// triage, the check of that triage before the agent runs, the switch-off of auto-merge before the push, and the claim check.
    /// The agent run that resolves a code conflict is the one of the caller; it gets the task read with <paramref name="getItem"/>.
    /// </summary>
    internal static (PoolConflictRequeue Requeue, PoolAutoMergeGuard Guard) CreateRequeue(
        ProjectTarget target, CliContext context, AutopilotConfig config, GitClient git, string worktreeRoot, LocalTaskService tasks,
        ITaskPullRequestSource source, Func<string, CancellationToken, Task<WorkItem?>> getItem,
        Func<WorkItem, string, IReadOnlyList<string>, CancellationToken, Task<bool>> resolveConflicts,
        PoolStateStore state, string runId, TimeProvider clock, GhProcessRun gh)
    {
        var (project, workspace) = target.RequireRegistered();
        var guard = AutoMergeGuard(target, config, tasks, source, gh);
        var mergeGate = new PublishedMergeGate(git, config,
            context.FactsCollectorFactory?.Invoke(config) ?? ProjectServices.CreateFacts(git, config, worktreeRoot, target.RepoRoot, target.DataFolder, workspace),
            new Autopilot.Core.Local.TriageStore(target.RepoRoot, target.DataFolder), getItem,
            id => Autopilot.Core.Local.ProjectPaths.RunFolder(target.RepoRoot, id, target.DataFolder));
        var updater = new PublishedBranchUpdater(git, config, worktreeRoot, mergeGate.JudgeAsync,
            async (taskId, dir, files, agentToken) => await getItem(taskId, agentToken).ConfigureAwait(false) is { } item
                && await resolveConflicts(item, dir, files, agentToken).ConfigureAwait(false),
            pushed: new PushedHeadStore(workspace, project.Key),
            confirmClaim: (taskId, claimToken) => new SourceClaimGuard(tasks, context.TaskSourceClient).ConfirmAsync(taskId, null, wait: false, claimToken),
            autoMergeOff: (taskId, prBranch, agentRan, offToken) => guard.SwitchOffBeforePushAsync(runId, taskId, prBranch, agentRan, clock.GetUtcNow(), offToken),
            precheck: mergeGate.CheckTriageAsync,
            log: context.Out.WriteLine);
        var requeue = new PoolConflictRequeue(tasks, new RunStore(workspace, project.Key), state, new PoolService(workspace, project.Key),
            new PoolRunEventStore(workspace, project.Key), new ConflictRequeueStore(workspace, project.Key, context.IsProcessAlive), source, config.BaseBranch, config, updater,
            id => Autopilot.Core.Local.ProjectPaths.RunFolder(target.RepoRoot, id, target.DataFolder), new PushedHeadStore(workspace, project.Key),
            log: context.Out.WriteLine);
        return (requeue, guard);
    }

    /// <summary>The guard of ADR 0289 with <c>gh</c>, for this look and the one of a pool run.</summary>
    public static PoolAutoMergeGuard AutoMergeGuard(ProjectTarget target, AutopilotConfig config, LocalTaskService tasks, ITaskPullRequestSource source, GhProcessRun run)
    {
        var (project, workspace) = target.RequireRegistered();
        return new PoolAutoMergeGuard(tasks, new RunStore(workspace, project.Key), new PoolRunEventStore(workspace, project.Key),
            new AutoMergeStore(workspace.ProjectFolder(project.Key)), source, config.BaseBranch,
            async (url, ct) =>
            {
                var off = await run("gh", ["pr", "merge", url, "--disable-auto"], target.RepoRoot, GhTimeout, null, ct).ConfigureAwait(false);
                return off.Succeeded ? null : (string.IsNullOrWhiteSpace(off.StandardError) ? $"exit {off.ExitCode}" : off.StandardError.Trim().Split('\n')[0].Trim());
            }, config);
    }
}
