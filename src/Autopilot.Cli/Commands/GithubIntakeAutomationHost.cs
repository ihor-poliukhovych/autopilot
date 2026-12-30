using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Intake;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Settings;
using Autopilot.Core.Tasks;

namespace Autopilot.Cli.Commands;

/// <summary>
/// Runs the built-in <c>github-intake</c> automation (ADR 0101) in the process of <c>schedule run github-intake</c>: it
/// builds the triage pipeline and, only when Autopilot mode and the pool master are on, the pool master, and hands them to
/// <see cref="GithubIntakeAutomation"/>. Agent runs count against the pool's daily budget.
/// </summary>
internal static class GithubIntakeAutomationHost
{
    public static async Task<BuiltInResult> RunAsync(CliContext context, ProjectTarget target, CancellationToken ct)
    {
        var (project, workspace) = target.RequireRegistered();
        var clock = TimeProvider.System;
        var settings = new ProjectSettingsService(target.RepoRoot, target.DataFolder);
        var github = settings.Read().Config.Intake.Github;
        if (!github.Enabled)
        {
            return new BuiltInResult(true, $"{GithubIntakeAutomationReport.NothingNew} the GitHub intake is off for this project.");
        }

        if (target.LocalTasks is not { } local)
        {
            return new BuiltInResult(false, "This project keeps its tasks in a tracker, so the GitHub intake does not apply.");
        }

        var config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
        var state = new PoolStateStore(workspace, project.Key);
        var pool = new PoolService(workspace, project.Key);
        var triage = new TriageStore(target.RepoRoot, target.DataFolder);
        var items = new LocalTaskWorkItemSource(local, triage);
        var budget = new PoolAgentRunBudget(state, config.Pool.Budget.MaxAgentRuns, clock, "intake");
        var agentRuns = new Autopilot.Core.Runs.AgentRunStore(workspace, project.Key);
        var startedAt = clock.GetUtcNow();
        GithubIntakeAutomationReport? report = null;
        var poolBefore = IntakePoolAutoStart.Snapshot(pool);

        var exit = await PipelineCommands.WithPipelineAsync(target, null, context, ct, async pipeline =>
        {
            Task<IReadOnlyList<WorkItemListEntry>> List(CancellationToken token) =>
                new WorkItemListService(items, triage, pool, new Autopilot.Core.Runs.RunStore(workspace, project.Key)).ListAsync(token);

            var automation = new GithubIntakeAutomation(local, context.IssueReader ?? new DefaultIssueReader(), List,
                async (id, token) => (await pipeline.TriageAsync(id, token).ConfigureAwait(false)).All(r => r.Succeeded),
                budget,
                (candidates, reserve, token) => DecideAsync(context, target, config, state, pool, items, clock, candidates, reserve, token),
                (id, _) => Task.FromResult(LocalTaskService.TryParseNumber(id, out var n) && local.Get(n) is { } task ? task.Body : string.Empty),
                clock,
                id => QueueAsAgentReady(state, pool, clock, id),
                config.AutoQueue,
                IntakePoolReview.ReviewsNeedsHuman(config.Pool, state) ? (ids, token) => ReviewAsync(context, target, ids, token) : null);
            report = await automation.RunAsync(github, ct).ConfigureAwait(false);
            return report.Succeeded ? ExitCodes.Ok : ExitCodes.Failure;
        }, onIntegrationBranch: true).ConfigureAwait(false);

        if (report is null)
        {
            return new BuiltInResult(false, "The GitHub intake could not start the triage; see the schedule's log.");
        }

        await IntakeConflictCheck.RunAsync(target, config, state, pool, clock, ct, context.GitHubRun, context.Out.WriteLine).ConfigureAwait(false);
        var cost = agentRuns.All().Where(r => r.StartedAt >= startedAt).Sum(r => r.CostUsd ?? 0m);
        return new BuiltInResult(report.Succeeded, report.Text + IntakePoolAutoStart.AfterIntake(context, target, state, pool, poolBefore, clock), cost > 0 ? cost : null);
    }

    /// <summary>
    /// <c>autoQueue agent-ready</c>: the task joins the end of the pool and an <c>intake-entry</c> decision is recorded, so Undo
    /// works and a task a person took out is not put back. Null on success, else why it was not queued.
    /// </summary>
    internal static string? QueueAsAgentReady(PoolStateStore state, PoolService pool, TimeProvider clock, string id)
    {
        if (state.Parked().Any(p => p.WorkItemId == id))
        {
            return "is parked.";
        }

        if (IntakePoolReview.Decided(state.Decisions(), id))
        {
            return "was queued before and taken out; it is not put back.";
        }

        state.AddDecision(id, DecisionKinds.IntakeEntry, IntakePoolReview.Question, IntakePoolReview.Options[0], "autoQueue agent-ready: triage found the task agent-ready.", PoolCategories.Other, clock.GetUtcNow());
        pool.Add(id);
        return null;
    }

    // The master review of the Inbox (same code, same rules), limited to the open needs-human tasks of this intake. A review that
    // cannot start (another one runs, the project is not set up) leaves the tasks waiting; it never fails the intake.
    private static async Task<MasterReviewResult?> ReviewAsync(CliContext context, ProjectTarget target, IReadOnlyList<string> ids, CancellationToken ct)
    {
        var (project, workspace) = target.RequireRegistered();
        try
        {
            return await PoolMasterReviewCommand.RunAsync(target, project, workspace, context, null, null, true, true, ct, ids.ToHashSet(StringComparer.Ordinal)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MasterReviewRefusedException or MasterReviewRunningException)
        {
            return null;
        }
    }

    private static async Task<IReadOnlyList<PoolDecision>> DecideAsync(CliContext context, ProjectTarget target, AutopilotConfig config, PoolStateStore state, PoolService pool,
        LocalTaskWorkItemSource items, TimeProvider clock, IReadOnlyList<IntakePoolItem> candidates, Func<string?, string, string?> reserve, CancellationToken ct)
    {
        // Without Autopilot mode and the master nothing joins the pool: the agent-ready tasks wait in the Inbox for a person.
        if (candidates.Count == 0 || !IntakePoolReview.Active(config.Pool, state) || !PoolMasterReview.MasterOn(config.Pool, state))
        {
            return [];
        }

        var (project, workspace) = target.RequireRegistered();
        var repoRoot = await GitClient.FindRepositoryRootAsync(target.RepoRoot, ct).ConfigureAwait(false);
        if (repoRoot is null)
        {
            return [];
        }

        var git = new GitClient(repoRoot, config.Identity is { } identity ? new GitIdentity(identity.Name, identity.Email) : null) { StripAgentTrailers = config.StripAgentTrailers, HooksOff = !string.IsNullOrWhiteSpace(config.Sandbox?.RunAs), PassEnvironment = config.PassEnvironment };
        var worktreeRoot = context.WorktreeRoot ?? GitClient.DefaultWorktreeRoot(repoRoot);
        var agentRuns = new Autopilot.Core.Runs.AgentRunRecorder(new Autopilot.Core.Runs.AgentRunStore(workspace, project.Key), clock);
        var master = new ClaudePoolMaster(ProjectServices.CreateRunner(context, config, target.RepoRoot, target.DataFolder, workspace), config.Pool.Master, repoRoot,
            Path.Combine(workspace.ProjectFolder(project.Key), "pool-master"), PoolUnattendedCommands.ReadRules(new ProjectSettingsService(target.RepoRoot, target.DataFolder)),
            git, () => IntegrationService.StoredBranch(workspace, project.Key), worktreeRoot, agentRuns);
        var limit = new PoolDecisionLimit(() => config.Pool.Master, state, clock);
        return await new IntakePoolReview(state, pool, () => config.Pool, clock, master).RunAsync(candidates, reserve, limit, ct).ConfigureAwait(false);
    }
}
