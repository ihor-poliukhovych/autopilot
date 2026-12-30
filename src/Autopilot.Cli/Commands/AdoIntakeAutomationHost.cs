using Autopilot.AzureDevOps;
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
/// Runs the built-in <c>ado-intake</c> automation (ADR 0175) in the process of <c>schedule run ado-intake</c>: the import of the
/// project's query as <c>ado import</c> does it (read only), the triage, and in Autopilot mode with the pool master on the master's
/// pool decision, handed to <see cref="AdoIntakeAutomation"/>. Agent runs count against the pool's daily budget.
/// </summary>
internal static class AdoIntakeAutomationHost
{
    public static async Task<BuiltInResult> RunAsync(CliContext context, ProjectTarget target, CancellationToken ct)
    {
        var (project, workspace) = target.RequireRegistered();
        var clock = TimeProvider.System;
        var intake = new ProjectSettingsService(target.RepoRoot, target.DataFolder).Read().Config.Intake.AzureDevOps;
        if (!intake.Enabled)
        {
            return new BuiltInResult(true, $"{AdoIntakeReport.NothingNew} the Azure DevOps intake is off for this project.");
        }

        var config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
        var module = AzureDevOpsModule.IsSelected(config.Modules.Publisher) ? config.Modules.Publisher
            : AzureDevOpsModule.IsSelected(config.Modules.WorkItems) ? config.Modules.WorkItems
            : null;
        if (module is null || !AzureDevOpsModule.IsSelected(config.Modules.WorkItems))
        {
            return new BuiltInResult(false, "This project does not take its tasks from Azure DevOps, so the Azure DevOps intake does not apply.");
        }

        var state = new PoolStateStore(workspace, project.Key);
        var pool = new PoolService(workspace, project.Key);
        var triage = new TriageStore(target.RepoRoot, target.DataFolder);
        var budget = new PoolAgentRunBudget(state, config.Pool.Budget.MaxAgentRuns, clock, "intake");
        var agentRuns = new Autopilot.Core.Runs.AgentRunStore(workspace, project.Key);
        var startedAt = clock.GetUtcNow();
        AdoIntakeReport? report = null;
        var poolBefore = IntakePoolAutoStart.Snapshot(pool);

        try
        {
            var items = ProjectServices.CreateModules(target.RepoRoot, config, target.DataFolder, target.LocalTasks).WorkItems;
            var exit = await PipelineCommands.WithPipelineAsync(target, null, context, ct, async pipeline =>
            {
                Task<IReadOnlyList<WorkItemListEntry>> List(CancellationToken token) =>
                    new WorkItemListService(items, triage, pool, new Autopilot.Core.Runs.RunStore(workspace, project.Key)).ListAsync(token);

                var automation = new AdoIntakeAutomation(
                    token => ImportAsync(context, target, config, module, project.Key, workspace, token),
                    List,
                    async (id, token) => (await pipeline.TriageAsync(id, token).ConfigureAwait(false)).All(r => r.Succeeded),
                    budget,
                    (candidates, reserve, token) => DecideAsync(context, target, config, state, pool, clock, candidates, reserve, token),
                    async (id, token) => (await items.GetAsync(id, token).ConfigureAwait(false))?.Body ?? string.Empty,
                    id => QueueAsAgentReady(state, pool, clock, id),
                    config.AutoQueue);
                report = await automation.RunAsync(intake, ct).ConfigureAwait(false);
                return report.Succeeded ? ExitCodes.Ok : ExitCodes.Failure;
            }, onIntegrationBranch: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AzureDevOpsException or AzureDevOpsAuthException or AzureDevOpsSettingsException or ProjectSetupException)
        {
            return new BuiltInResult(false, "Could not check: " + ex.Message);
        }

        if (report is null)
        {
            return new BuiltInResult(false, "The Azure DevOps intake could not start the triage; see the schedule's log.");
        }

        var cost = agentRuns.All().Where(r => r.StartedAt >= startedAt).Sum(r => r.CostUsd ?? 0m);
        return new BuiltInResult(report.Succeeded, report.Text + IntakePoolAutoStart.AfterIntake(context, target, state, pool, poolBefore, clock), cost > 0 ? cost : null);
    }

    /// <summary>The existing import, as <c>autopilot ado import</c> runs it: read only on the Azure DevOps side.</summary>
    private static async Task<TrackerImportReport> ImportAsync(CliContext context, ProjectTarget target, AutopilotConfig config, ModuleConfig module, string projectKey,
        Autopilot.Core.Workspace.Workspace workspace, CancellationToken ct)
    {
        using var ado = AzureDevOpsModule.Create(module, target.RepoRoot, config.BaseBranch, NamingTemplates.TaskBranchPrefix(config), false, context.AzureDevOps, config.Remote, config.Publisher.Draft);
        var iteration = new ReleaseCatalog(config.Releases).IterationOfChosen(null);
        return await new TrackerImportService(new LocalTaskService(workspace, projectKey))
            .ImportAsync(ado.WorkItemsIn(iteration), null, false, ct, ado.Settings.DoneStates).ConfigureAwait(false);
    }

    /// <summary><c>autoQueue agent-ready</c>: as the GitHub intake does it; the item joins the end of the pool with an Undo-able decision.</summary>
    private static string? QueueAsAgentReady(PoolStateStore state, PoolService pool, TimeProvider clock, string id)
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

    private static async Task<IReadOnlyList<PoolDecision>> DecideAsync(CliContext context, ProjectTarget target, AutopilotConfig config, PoolStateStore state, PoolService pool,
        TimeProvider clock, IReadOnlyList<IntakePoolItem> candidates, Func<string?, string, string?> reserve, CancellationToken ct)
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
