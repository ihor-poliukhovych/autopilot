using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.PullRequests;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Settings;
using Autopilot.Core.Tasks;
using Autopilot.Core.Updates;

namespace Autopilot.Cli.Commands;

/// <summary>Everything of <c>pool</c> that belongs to unattended runs: starting one, its settings, decisions, parked tasks and the integration branch.</summary>
internal static class PoolUnattendedCommands
{
    /// <summary>The options of <c>pool run</c> that this feature adds.</summary>
    public sealed record RunOptions(Option<bool> Unattended, Option<string?> Until, Option<string?> OnlyOn, Option<bool> Scheduled, Option<bool> ResumeLimit, Option<string?> IntegrationBranch, Option<string?> Release, Option<string?> LinkTasks, Option<string?> StartedBy, Option<string?> UntilAt)
    {
        public static RunOptions Create() => new(
            new Option<bool>("--unattended") { Description = "Run without a person: the pool master answers questions and classifies failures; what it must not decide is parked. Overrides pool.unattended." },
            new Option<string?>("--until") { Description = "Start no new task after this time of day, HH:mm (local time)." },
            new Option<string?>("--only-on") { Description = "Run only on this date, yyyy-MM-dd (used by one-time schedules).", Hidden = true },
            new Option<bool>("--scheduled") { Description = "Marks a run started by the schedule, so a missed run is not started twice.", Hidden = true },
            new Option<bool>("--resume-limit") { Description = "Marks the start scheduled for the end of a usage limit: it runs only once that pause has passed.", Hidden = true },
            new Option<string?>("--integration-branch") { Description = "Name for a new integration branch (a run of one task group puts the group id in it). Ignored when the project already has one.", Hidden = true },
            new Option<string?>("--release") { Description = "Cover one release: a release name, or \"none\" for the tasks without a release. The run takes only queued tasks of that release and builds on its own integration branch cut from the release branch. Fixed when the run starts." },
            new Option<string?>("--link-tasks") { Description = "Comma-separated task ids of a group run: in Autopilot mode the master proposes depends-on links between them and adds them before the run starts (#823).", Hidden = true },
            new Option<string?>("--started-by") { Description = "What started this run, when not a person or the schedule (an auto-start passes its reason); recorded in the run's timeline.", Hidden = true },
            new Option<string?>("--until-at") { Description = "The absolute stop time (ISO 8601) of the run this one replaces; it takes the place of the next --until time of day. Passed by the watchdog.", Hidden = true });
    }

    public static async Task<int> RunPoolAsync(ProjectTarget target, CliContext context, RunOptions run, int? limit, bool unattended, string? until, string? onlyOn, bool scheduled, bool resumeLimit, string? integrationBranch, string? releaseScope, string? linkTasks, string? startedBy, string? untilAt, CancellationToken ct)
    {
        var (project, workspace) = target.RequireRegistered();
        var clock = TimeProvider.System;
        if (onlyOn is not null && onlyOn != clock.GetLocalNow().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))
        {
            await context.Out.WriteLineAsync($"Not {onlyOn}, so this one-time run does nothing today.").ConfigureAwait(false);
            return ExitCodes.Ok;
        }

        TimeOnly? stopAt = null;
        if (until is not null)
        {
            stopAt = ScheduleService.NormalizeTime(until) is { } text
                ? TimeOnly.ParseExact(text, "HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                : throw new UsageException($"--until \"{until}\" is not a time of day. Use HH:mm, for example 06:00.");
        }

        var schedule = new ScheduleService(workspace, project.Key, context.Scheduler ?? (OperatingSystem.IsWindows() ? new WindowsTaskScheduler() : new CronScheduler()), null, JobDefaults.WorkingDirectory(workspace));
        if (scheduled)
        {
            schedule.MarkStarted();
        }

        if (resumeLimit)
        {
            switch (UsageLimitRestart.Decide(new PoolStateStore(workspace, project.Key).CurrentPause(), clock.GetUtcNow()))
            {
                case LimitRestart.TooEarly:
                    await context.Out.WriteLineAsync("The usage limit has not reset yet, so this start does nothing.").ConfigureAwait(false);
                    return ExitCodes.Ok;
                case LimitRestart.Obsolete:
                    await schedule.RemoveResumeAsync(ct).ConfigureAwait(false);
                    await context.Out.WriteLineAsync("There is no usage limit pause to resume from. The scheduled start is removed.").ConfigureAwait(false);
                    return ExitCodes.Ok;
            }

            // ADR 0343: the resume starts the project's checked start script when it has one, never a plain run in this process.
            var state0 = new PoolStateStore(workspace, project.Key);
            var limitPause = state0.CurrentPause();
            var start = PoolScriptStarter.TryStart(workspace, project.Key, target.RepoRoot, context.JobLauncher ?? new Autopilot.Core.Jobs.DetachedProcessLauncher(),
                context.IsProcessAlive ?? ProjectRunLock.IsAlive, clock.GetUtcNow(),
                () =>
                {
                    state0.Resume();
                    schedule.RemoveResumeAsync(ct).GetAwaiter().GetResult();
                }, limitPause);
            if (start is null)
            {
                await context.Out.WriteLineAsync(
                    "The pool is started without the environment of the earlier run. Set pool.startCommand to start it with a script that keeps it.").ConfigureAwait(false);
            }
            else
            {
                switch (start.Outcome)
                {
                    case ScriptStartOutcome.Started:
                        await context.Out.WriteLineAsync($"The pool was started by its start script {start.Script.Setting}.").ConfigureAwait(false);
                        return ExitCodes.Ok;
                    case ScriptStartOutcome.AlreadyStarting:
                        await context.Out.WriteLineAsync($"No second pool run is started: {start.Message}").ConfigureAwait(false);
                        return ExitCodes.Ok;
                    case ScriptStartOutcome.Skipped:
                        await context.Out.WriteLineAsync($"Nothing is started, and the pause stays as it is: {start.Message}").ConfigureAwait(false);
                        return ExitCodes.Ok;
                    default:
                        await schedule.RemoveResumeAsync(ct).ConfigureAwait(false);
                        await context.Out.WriteLineAsync($"{PoolStateStore.HeldStartPrefix}{start.Message}. The pool stays paused.").ConfigureAwait(false);
                        return ExitCodes.Failure;
                }
            }
        }

        // ADR 0293: a scheduled start runs without the start script's environment, so it does not lift that hold.
        if (scheduled && new PoolStateStore(workspace, project.Key).CurrentPause() is { } held && PoolStateStore.IsHeldStart(held))
        {
            new PoolStateStore(workspace, project.Key).AppendPoolLog(
                $"{clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture)} scheduled start: does nothing. {held.Reason}");
            await context.Out.WriteLineAsync($"This scheduled start does nothing. {held.Reason}").ConfigureAwait(false);
            return ExitCodes.Ok;
        }

        AutopilotConfig config;
        try
        {
            config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
        }
        catch (ConfigException ex)
        {
            await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return ExitCodes.Failure;
        }

        var repoRoot = await GitClient.FindRepositoryRootAsync(target.RepoRoot, ct).ConfigureAwait(false);
        if (repoRoot is null)
        {
            await context.Error.WriteLineAsync($"{target.RepoRoot} is not in a git repository.").ConfigureAwait(false);
            return ExitCodes.Failure;
        }

        var git = GitClient.ForConfig(repoRoot, config);
        var worktreeRoot = context.WorktreeRoot ?? GitClient.DefaultWorktreeRoot(repoRoot);
        // ADR 0102: a run covers one release, fixed here. "none" is the tasks without a release (today's branch).
        var catalog = new ReleaseCatalog(config.Releases);
        if (!catalog.TryRunScope(releaseScope, out var scope))
        {
            throw new UsageException($"--release \"{releaseScope}\" is not a defined release. Use one of: {string.Join(", ", catalog.Items.Select(r => r.Name).Append(ReleaseCatalog.None))}.");
        }

        var scopedRelease = scope == ReleaseCatalog.None ? null : catalog.Find(scope);
        var defaulted = scope is not null && string.IsNullOrWhiteSpace(releaseScope);

        var integration = new IntegrationService(workspace, project.Key, git, config, worktreeRoot, null, scopedRelease?.Name, scopedRelease?.Branch)
        {
            CiChecks = string.Equals(config.Gate.Scope, GateScopes.Ci, StringComparison.Ordinal) ? new Autopilot.Core.PullRequests.GhCliCiChecksSource(repoRoot) : null,
        };
        // Fetch the project's own base (its remote and base branch) before the integration branch is cut from it. The tasks
        // inside the pool do not fetch again: their base is the integration branch.
        var baseFetchWarning = await Autopilot.Core.Git.BaseFetch.RunAsync(config, git, null, ct).ConfigureAwait(false);
        if (scopedRelease is not null)
        {
            // A release run builds on the release branch, so that one is fetched too.
            var releaseWarning = await Autopilot.Core.Git.BaseFetch.RunAsync(config with { BaseBranch = scopedRelease.Branch }, git, null, ct).ConfigureAwait(false);
            baseFetchWarning ??= releaseWarning;
        }

        string? branch;
        try
        {
            branch = await integration.EnsureBranchAsync(clock.GetUtcNow(), ct, integrationBranch).ConfigureAwait(false);
        }
        catch (GitException ex)
        {
            await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return ExitCodes.Failure;
        }

        if (integration.LastCarry.Carried.Count > 0)
        {
            await context.Out.WriteLineAsync($"Carried into {branch}: task {string.Join(", task ", integration.LastCarry.Carried)} (merged earlier into an integration branch that never reached the base branch).").ConfigureAwait(false);
        }

        foreach (var (carryId, carryReason) in integration.LastCarry.PutBack)
        {
            await context.Out.WriteLineAsync($"Put back in the pool: task {carryId}. The carry into {branch} failed: {carryReason}").ConfigureAwait(false);
        }

        if (branch is not null && await integration.StalenessAsync(ct).ConfigureAwait(false) is { } stale)
        {
            await context.Out.WriteLineAsync("Warning: " + stale.Message).ConfigureAwait(false);
        }

        // ADR 0124: the remote copy of the branch, fetched now, so a commit someone pushed there is said at the start.
        if (branch is not null && await integration.RemoteStateAsync(ct, fetch: true).ConfigureAwait(false) is { InSync: false } remote)
        {
            await context.Out.WriteLineAsync("Warning: " + remote.Message).ConfigureAwait(false);
        }

        // With integration off there is no integration branch: a release run's tasks start from and target the release branch.
        var taskBase = branch ?? scopedRelease?.Branch;
        var taskConfig = branch is null && scopedRelease is not null ? config with { BaseBranch = scopedRelease.Branch } : config;

        var state = new PoolStateStore(workspace, project.Key);
        Autopilot.Core.Pipeline.AutopilotPipeline pipeline;
        try
        {
            pipeline = await ProjectServices.CreatePipelineAsync(target.RepoRoot, context, ct, null, target.DataFolder, target.LocalTasks,
                c => (taskBase is null ? c : c with { BaseBranch = taskBase }) with { FetchBeforeRun = false },
                PipelineCommands.TriageLockFor(target, context),
                w => w is LocalTaskWorkItemSource ? w : new PoolNotesWorkItemSource(w, state),
                trackerCopies: ProjectServices.TrackerCopiesOf(target)).ConfigureAwait(false);
        }
        catch (ProjectSetupException ex)
        {
            await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return ExitCodes.Failure;
        }

        // ADR 0291: "pool integration new" during the run is followed at the next merge; tasks started after that use the new branch.
        if (branch is not null)
        {
            pipeline.BaseBranchNow = () => integration.CurrentBranch();
        }

        var triage = new TriageStore(target.RepoRoot, target.DataFolder);
        var items = target.LocalTasks is { } local
            ? new LocalTaskWorkItemSource(local, triage)
            : ProjectServices.CreateModules(target.RepoRoot, config, target.DataFolder, target.LocalTasks, adoOptions: context.AzureDevOps).WorkItems;
        var settings = new ProjectSettingsService(target.RepoRoot, target.DataFolder);
        // Autopilot mode is one workspace switch now: the old per-project key moves there (D-036).
        AutopilotModeMigration.MoveToWorkspace(new Autopilot.Core.Workspace.WorkspaceSettings(workspace), settings.Path);
        var current = config;
        var webhook = config.Notifications.Webhook;
        var lastSync = config;
        AutopilotConfig ReadSync()
        {
            // Read again each time, so a changed sync.onChange applies to the next event. A bad file keeps the last good one.
            try
            {
                lastSync = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
            }
            catch (ConfigException)
            {
                // Keep the last good settings.
            }

            return lastSync;
        }

        var httpRelays = new HttpIntakeAutomationHost.RelayHolder(workspace, project.Key, () => ReadSync().Intake.Http, clock, target.RepoRoot, target.DataFolder, say: context.Out.WriteLine);

        PoolConfig ReadPool()
        {
            // Read again each time: a person may move the concurrency slider while the pool runs.
            try
            {
                current = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
            }
            catch (ConfigException)
            {
                // Keep the last good settings.
            }

            return current.Pool;
        }

        var inAppContainer = (context.AppContainerDetector ?? Autopilot.Core.Process.AppContainer.Detect)();
        if (inAppContainer)
        {
            await context.Out.WriteLineAsync("WARN  " + Autopilot.Core.Process.AppContainer.RunLogWarning).ConfigureAwait(false);
        }

        var agentRuns = new Autopilot.Core.Runs.AgentRunRecorder(new Autopilot.Core.Runs.AgentRunStore(workspace, project.Key), clock);
        // --model and --effort reach this runner through the context, but it applies them to implementer runs only:
        // the master keeps its own model (pool.master.model), so a flag meant for the code does not change the judge.
        var master = new ClaudePoolMaster(ProjectServices.CreateRunner(context, config, target.RepoRoot, target.DataFolder, workspace), config.Pool.Master, repoRoot,
            Path.Combine(workspace.ProjectFolder(project.Key), "pool-master"), ReadRules(settings),
            git, () => branch is null ? taskBase : integration.CurrentBranch() ?? taskBase, worktreeRoot, agentRuns);
        // ADR 0227: a published task whose pull request conflicts with main goes back in the pool. Read only on GitHub.
        var conflictSource = target.LocalTasks is null ? null : await Autopilot.Core.Tasks.GhTaskPullRequests.ForRepositoryAsync(target.RepoRoot, config.Remote, ct).ConfigureAwait(false);
        Autopilot.Core.Pool.PoolMergedPullRequests MergedLookup(Autopilot.Core.Tasks.LocalTaskService mergedTasks)
        {
            var closer = new Autopilot.Core.Tasks.MergedTaskCloser(mergedTasks, new Autopilot.Core.Runs.RunStore(workspace, project.Key), state,
                new PoolService(workspace, project.Key), git, config.BaseBranch, null,
                new Autopilot.Core.Intake.GitHubIssueCloseOnMerge(mergedTasks, new Autopilot.Core.Intake.GhCliIssueCloser()),
                () => settings.Read().Config.Intake.Github, () => integration.Info().FinalPrUrl, remote: config.Remote,
                releaseBranch: Autopilot.Core.Tasks.MergedTaskCloser.ReleaseBranchLookup(config, repoRoot));
            return new Autopilot.Core.Pool.PoolMergedPullRequests(mergedTasks, new Autopilot.Core.Runs.RunStore(workspace, project.Key),
                new PoolService(workspace, project.Key), state,
                new Autopilot.Core.PullRequests.AutoMergeStore(workspace.ProjectFolder(project.Key)), conflictSource!, config.BaseBranch,
                closer.CloseAsync, config);
        }

        // So that Update and the watchdog can start this run again the same way (same program, project and options).
        // Saved by the runner once it holds the project lock, so a refused second run never replaces it.
        void RecordCommand(DateTimeOffset? deadline)
        {
            try
            {
                var (file, prefix) = ProgramLocation.Current(context);
                List<string> again = [.. prefix, "pool", "run", "--project", project.Key, "--workspace", workspace.Root];
                if (unattended) { again.Add("--unattended"); }
                if (limit is { } max) { again.AddRange(["--limit", max.ToString(System.Globalization.CultureInfo.InvariantCulture)]); }
                if (stopAt is { } stopTime) { again.AddRange(["--until", stopTime.ToString("HH\\:mm", System.Globalization.CultureInfo.InvariantCulture)]); }
                if (integrationBranch is not null) { again.AddRange(["--integration-branch", integrationBranch]); }
                if (scope is not null) { again.AddRange(["--release", scope]); }
                if (linkTasks is not null) { again.AddRange(["--link-tasks", linkTasks]); }
                PoolRunCommandStore.Save(workspace, project.Key, new PoolRunCommand(Environment.ProcessId, file, again, Autopilot.Core.Scheduling.JobDefaults.WorkingDirectory(workspace), Deadline: deadline));
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
            {
                context.Error.WriteLine($"Could not record how this run was started, so Update cannot start it again: {ex.Message}");
            }
        }

        var runner = new PoolRunner(new PoolService(workspace, project.Key), new Autopilot.Core.Runs.RunStore(workspace, project.Key),
            new ProjectRunLock(workspace, context.IsProcessAlive), project.Key, pipeline.ImplementAsync,
            new PoolRunOptions
            {
                Config = ReadPool,
                RiskPaths = () => current.RiskPaths,
                StaleRetriageMax = () => current.Triage.AutoRetriageMax,
                RunFolder = id => ProjectPaths.RunFolder(target.RepoRoot, id, target.DataFolder),
                MachineLoad = new SystemMachineLoad(),
                ProcessProbe = new SystemProcessProbe(),
                SignIns = new Autopilot.Core.Workspace.ClaudeSignInRotation(workspace),
                SignInUsage = new Autopilot.Core.Workspace.ClaudeSignInUsageReader(workspace, Autopilot.ClaudeCode.ClaudeUsageProbes.Create("claude")),
                // A project added without a passing build and test starts only its setup task until the warning is off.
                SetupTask = () => Autopilot.Core.Workspace.SetupWarning.ActiveTask(workspace, new Autopilot.Core.Workspace.ProjectRegistry(workspace).Get(project.Key) ?? project)?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Unattended = unattended ? true : null,
                Release = scope,
                StartedBy = startedBy,
                ReleaseOf = scope is null
                    ? null
                    : async (id, token) => await items.GetAsync(id, token).ConfigureAwait(false) is { } item ? catalog.ReleaseOf(item.Labels, item.Iteration) : null,
                Master = master,
                Tasks = new PipelinePoolTasks(pipeline, items, triage, target.LocalTasks, git, taskConfig, integration, state, clock,
                    copies: target.LocalTasks is null ? new LocalTaskService(workspace, project.Key) : null),
                Research = new Autopilot.Core.Research.PipelinePoolResearch(items, target.LocalTasks,
                    new Autopilot.Core.Research.ResearchRunner(ProjectServices.CreateRunner(context, config, target.RepoRoot, target.DataFolder, workspace), repoRoot,
                        Path.Combine(workspace.ProjectFolder(project.Key), "research"),
                        Path.Combine(workspace.ProjectFolder(project.Key), "research-runs"),
                        config.Roles.Research, git, () => taskBase, worktreeRoot,
                        new Autopilot.Core.Research.ResearchFolderApprovalStore(workspace, project.Key), config)),
                State = state,
                ContainmentFolder = Path.Combine(workspace.ProjectFolder(project.Key), "containment"),
                TaskLock = new TaskRunLock(workspace, context.IsProcessAlive),
                IsProcessAlive = context.IsProcessAlive,
                Clock = clock,
                Until = stopAt,
                UntilAt = stopAt is not null && untilAt is not null
                    ? (DateTimeOffset.TryParse(untilAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var absolute)
                        ? absolute
                        : throw new UsageException($"--until-at \"{untilAt}\" is not a date and time (ISO 8601)."))
                    : null,
                OnStarted = RecordCommand,
                Events = new PoolRunEventStore(workspace, project.Key),
                History = new PoolRunHistoryStore(workspace),
                IntegrationBranch = () => branch is null ? null : integration.CurrentBranch() ?? branch,
                FinalPrUrl = () => integration.Info().FinalPrUrl,
                AppContainerDetector = () => inAppContainer,
                FetchBase = _ => Task.FromResult(baseFetchWarning),
                ReleaseCheck = target.LocalTasks is { } releaseTasks
                    ? token => new Autopilot.Core.Tasks.MergedTaskCloser(releaseTasks, new Autopilot.Core.Runs.RunStore(workspace, project.Key), state,
                        new PoolService(workspace, project.Key), git, config.BaseBranch, null,
                        new Autopilot.Core.Intake.GitHubIssueCloseOnMerge(releaseTasks, new Autopilot.Core.Intake.GhCliIssueCloser()),
                        () => settings.Read().Config.Intake.Github, () => integration.Info().FinalPrUrl, remote: config.Remote,
                        integration: () => integration.Info() is { Branch: { } b } i ? (b, i.Merges) : null,
                        releaseBranch: Autopilot.Core.Tasks.MergedTaskCloser.ReleaseBranchLookup(config, repoRoot)).CloseReleasedAsync(token)
                    : null,
                ConflictCheck = target.LocalTasks is { } conflictTasks && conflictSource is not null
                    ? async (runId, token) =>
                    {
                        var head = await git.TryGetCommitAsync($"{config.Remote}/{config.BaseBranch}", token).ConfigureAwait(false)
                            ?? await git.TryGetCommitAsync(config.BaseBranch, token).ConfigureAwait(false);
                        // ADR 0241: a conflicting published branch is first updated in its own branch (no new attempt branch).
                        // ADR 0301: the full merge gate (facts of the gate and its rules) judges the task's own change against the new base.
                        var (requeue, autoMergeGuard) = IntakeConflictCheck.CreateRequeue(target, context, config, git, worktreeRoot, conflictTasks, conflictSource,
                            items.GetAsync, pipeline.ResolvePublishedConflictsAsync,
                            state, runId, clock, context.GitHubRun ?? Autopilot.Core.Process.ProcessRunner.RunAsync);
                        // ADR 0289: auto-merge stays bound to the commit it was decided for. The look comes before the requeue,
                        // which can take long or fail, and again after it, as it may have pushed to a published branch.
                        await autoMergeGuard
                            .RunAroundAsync(runId, clock.GetUtcNow, work => requeue.RunAsync(runId, head, clock.GetUtcNow(), work), token).ConfigureAwait(false);
                    }
                    : null,
                RunningMergedCheck = target.LocalTasks is { } runningTasks && conflictSource is not null
                    ? (ids, token) => MergedLookup(runningTasks).RunRunningAsync(ids, token)
                    : null,
                CiReworkCheck = target.LocalTasks is { } reworkTasks && conflictSource is not null
                    ? (id, token) => new Autopilot.Core.Pool.PoolCiReworkCheck(reworkTasks, new PoolService(workspace, project.Key), conflictSource, config.BaseBranch,
                        taskId => Autopilot.Core.Local.ProjectPaths.RunFolder(target.RepoRoot, taskId, target.DataFolder)).SkipAsync(id, token)
                    : null,
                MergedCheck = target.LocalTasks is { } mergedTasks && conflictSource is not null
                    ? (ids, autoOnly, token) => MergedLookup(mergedTasks).RunAsync(ids, autoOnly, token)
                    : null,
                ScheduleRestart = async (at, left, token) =>
                {
                    var command = BackendCommands.ProgramCommandLine(context, project.Key, workspace) + " pool run --unattended --resume-limit"
                        + (left is { } n ? $" --limit {n}" : string.Empty)
                        + (stopAt is { } stop ? $" --until {stop:HH\\:mm}" : string.Empty)
                        + (scope is null ? string.Empty : $" --release \"{scope}\"");
                    try
                    {
                        await schedule.InstallResumeAsync(at, command, token).ConfigureAwait(false);
                        return null;
                    }
                    catch (Autopilot.Core.Workspace.WorkspaceException ex)
                    {
                        return ex.Message;
                    }
                },
                AgentRuns = agentRuns,
                TaskRuns = new Autopilot.Core.Runs.PipelineRunStore(workspace, project.Key),
                ResolveModels = id => ModelFlags.ResolveImplementer(target, context, id),
                Sync = new Autopilot.Core.Sync.CompositeSyncPublisher(new Autopilot.Core.Sync.TaskEventPublisher(Autopilot.Core.Sync.TaskEventLog.For(workspace, project.Key), id => ProjectPaths.RunFolder(target.RepoRoot, id, target.DataFolder)),
                    new Autopilot.Core.Sync.OutboundSyncService(project.Key, target.RepoRoot,
                    () => ReadSync().Sync.OnChange,
                    () => ReadSync().PassEnvironment,
                    number => target.LocalTasks?.Get(number),
                    clock,
                    outbox: new Autopilot.Core.Sync.SyncOutbox(Autopilot.Core.Local.ProjectPaths.SyncOutboxFolder(target.RepoRoot, target.DataFolder)),
                    warnings: new Autopilot.Core.Sync.SyncWarningStore(Autopilot.Core.Local.ProjectPaths.SyncOutboxFolder(target.RepoRoot, target.DataFolder)),
                    progress: number => Autopilot.Core.Sync.TaskProgress.Read(workspace, project.Key, target.RepoRoot, target.DataFolder, number.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                    ProjectServices.CreateWriteBack(project.Key, target, context, () => ReadSync(), clock),
                    httpRelays),
                // ADR 0261: with intake.http on, ready tasks are claimed and imported and the held leases renewed while this run lives.
                SourceClaimCheck = HttpIntakeAutomationHost.CreateTick(target, workspace, project.Key, clock, httpRelays, context),
                SourceClaimInterval = HttpIntakeAutomationHost.TickInterval(config.Intake.Http),
                Notifier = new Autopilot.Core.Notifications.WebhookNotifier(
                    new HttpClient(Autopilot.Core.Net.OutboundHostGuard.NoRedirectHandler(), disposeHandler: true) { Timeout = Autopilot.Core.Notifications.WebhookNotifier.Timeout },
                    () =>
                    {
                        // Its own read: no shared state with ReadPool, which the run loop uses. A bad file keeps the last good webhook.
                        try
                        {
                            webhook = ConfigLoader.Load(target.RepoRoot, target.DataFolder).Notifications.Webhook;
                        }
                        catch (ConfigException)
                        {
                            // Keep the last good settings.
                        }

                        return webhook;
                    },
                    async (id, token) => (await items.GetAsync(id, token).ConfigureAwait(false))?.Title,
                    clock,
                    (id, state, delivery) =>
                    {
                        context.Error.WriteLine($"Task {id}: {Autopilot.Core.Notifications.WebhookFailure.Summary(state, delivery)}");
                        Autopilot.Core.Notifications.WebhookFailure.Record(target.LocalTasks, id, state, delivery);
                    },
                    null,
                    w => Autopilot.Core.Notifications.WebhookSecret.Resolve(w,
                        new Autopilot.Core.Workspace.WorkspaceSettings(workspace), project.Key),
                    null,
                    id => Autopilot.Core.Sync.TaskProgress.Read(workspace, project.Key, target.RepoRoot, target.DataFolder, id)),
            });

        pipeline.StageReporter = runner.ReportStage;
        pipeline.StepReporter = runner.ReportStep;
        pipeline.SlotWaiter = runner.ResumeSlotAsync;
        pipeline.AgentRunRecorder = agentRuns;
        // ADR 0052: the time a gate waits for another task's build and test does not count against the task's hours.
        pipeline.GateWaited = (id, started, waited) => state.AddTaskWait(id, started, waited);

        if (branch is not null)
        {
            await context.Out.WriteLineAsync($"Integration branch: {branch} (task branches start from it; nothing is merged into {integration.BaseBranch}).").ConfigureAwait(false);
        }

        if (scope is not null)
        {
            var how = !defaulted ? string.Empty
                : scopedRelease is null ? " No --release was given and no release is current."
                : " No --release was given, so this is the current release.";
            await context.Out.WriteLineAsync((scopedRelease is null
                ? "Release: none (only tasks without a release)."
                : $"Release: {scopedRelease.Name} (only tasks of this release; branch {scopedRelease.Branch}).") + how).ConfigureAwait(false);
        }

        await PoolLinkPlanCommand.LinkGroupAsync(target, config, state, master, linkTasks, context, ct).ConfigureAwait(false);
        await InboxCommand.QueueAutoRetriageAsync(target, config, items, context, ct).ConfigureAwait(false);
        if (OperatingSystem.IsWindows())
        {
            PoolStateStore.DefaultHostEvents ??= new WindowsHostEventLog();
        }

        // An exception nobody handles ends the process; the pool log keeps its type, message and stack first.
        UnhandledExceptionEventHandler onUnhandled = (_, e) =>
        {
            if (e.ExceptionObject is Exception crash)
            {
                state.LogCrash(TimeProvider.System.GetUtcNow(), Environment.ProcessId, null, crash);
            }
        };
        EventHandler<UnobservedTaskExceptionEventArgs> onUnobserved = (_, e) => state.LogCrash(TimeProvider.System.GetUtcNow(), Environment.ProcessId, null, e.Exception);
        AppDomain.CurrentDomain.UnhandledException += onUnhandled;
        TaskScheduler.UnobservedTaskException += onUnobserved;
        PoolRunResult result;
        try
        {
            result = await runner.RunAsync(limit, workspace.ProjectFolder(project.Key), ct).ConfigureAwait(false);
        }
        finally
        {
            AppDomain.CurrentDomain.UnhandledException -= onUnhandled;
            TaskScheduler.UnobservedTaskException -= onUnobserved;
        }

        await context.Out.WriteLineAsync(
            $"Done {result.Done.Count}, rejected {result.Rejected.Count}, needs a person {result.NeedsHuman.Count}, parked {result.Parked.Count}, not reached {result.NotReached.Count}.").ConfigureAwait(false);
        if (result.StoppedBecause is not null)
        {
            await context.Error.WriteLineAsync(result.StoppedBecause).ConfigureAwait(false);
        }

        // The start after a limit has done its work once no limit pause is left; a new one replaced the job already.
        if (resumeLimit && UsageLimitRestart.Decide(state.CurrentPause(), clock.GetUtcNow()) == LimitRestart.Obsolete)
        {
            await schedule.RemoveResumeAsync(ct).ConfigureAwait(false);
        }

        await context.Out.WriteLineAsync($"Report: {result.ReportPath}").ConfigureAwait(false);
        // The only line outside the item's paths: the pool run is where "after a pool run" happens. The logic is in KbCommand.
        await KbCommand.AfterPoolRunAsync(target, context, result.Done.Count, ct).ConfigureAwait(false);
        await CopyReportToOutAsync(target, context, result.ReportPath).ConfigureAwait(false);

        if (onlyOn is not null && (await schedule.ShowAsync(ct).ConfigureAwait(false))?.Plan.Repeat == ScheduleRepeats.None)
        {
            await schedule.RemoveAsync(ct).ConfigureAwait(false);
        }

        return result.Succeeded ? ExitCodes.Ok : ExitCodes.Failure;
    }

    /// <summary>
    /// A scheduled run may read only the project's out folder, so a copy of the report goes there. Trouble is only printed:
    /// the pool's exit code never changes.
    /// </summary>
    internal static async Task CopyReportToOutAsync(ProjectTarget target, CliContext context, string? reportPath)
    {
        if (reportPath is null || !File.Exists(reportPath))
        {
            return;
        }

        try
        {
            var outFolder = Autopilot.Core.Local.ProjectPaths.OutFolder(target.RepoRoot, target.DataFolder);
            Directory.CreateDirectory(outFolder);
            File.Copy(reportPath, Path.Combine(outFolder, Autopilot.Core.Pool.PoolRunner.ReportFileName), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await context.Error.WriteLineAsync("Could not copy the pool report to the out folder: " + ex.Message).ConfigureAwait(false);
        }
    }

    internal static string ReadRules(ProjectSettingsService settings)
    {
        try
        {
            var text = new System.Text.StringBuilder();
            foreach (var file in settings.ListContextFiles())
            {
                if (settings.ReadContext(file) is { } body && text.Length < 20_000)
                {
                    text.AppendLine($"--- {file}").AppendLine(body);
                }
            }

            return text.ToString();
        }
        catch (Exception ex) when (ex is ConfigException or SettingsInvalidException or IOException)
        {
            return string.Empty;
        }
    }

    public static void AddTo(Command pool, ProjectOptions options, CliContext context)
    {
        pool.Subcommands.Add(Settings(options, context));
        pool.Subcommands.Add(Status(options, context));
        pool.Subcommands.Add(Pause(options, context));
        pool.Subcommands.Add(Resume(options, context));
        pool.Subcommands.Add(PoolSelfUpdateCommand.Create(options, context));
        pool.Subcommands.Add(Decisions(options, context));
        pool.Subcommands.Add(PoolSignalsCommand.Create(options, context));
        pool.Subcommands.Add(PoolMasterReviewCommand.Create(options, context));
        pool.Subcommands.Add(PoolLinkPlanCommand.Create(options, context));
        pool.Subcommands.Add(Parked(options, context));
        pool.Subcommands.Add(Unpark(options, context));
        pool.Subcommands.Add(ApproveAssertions(options, context));
        pool.Subcommands.Add(IntegrationCommand(options, context));
    }

    private static Option<bool> Json() => new("--json") { Description = "Print JSON." };

    private static readonly JsonSerializerOptions JsonOut = Autopilot.Core.SharedFormats.IndentedWebJson;

    // ---------- settings ----------

    private static Command Settings(ProjectOptions options, CliContext context)
    {
        var unattended = new Option<bool?>("--unattended") { Description = "true or false: run without a person watching." };
        var concurrency = new Option<int?>("--concurrency") { Description = $"How many agents work at once, 1 to {PoolConfig.MaxConcurrency}. Takes effect for the next task a running pool starts." };
        var master = new Option<bool?>("--master") { Description = "true or false: the pool master answers questions and classifies failures." };
        var maxRuns = new Option<int?>("--max-agent-runs") { Description = "Most agent runs in 24 hours." };
        var stopAt = new Option<int?>("--stop-at-usage") { Description = "Saved, but not active: no usage source is connected, so the usage stop does nothing." };
        var integration = new Option<bool?>("--integration") { Description = "true or false: task PRs go into an integration branch. Turning it off sends each task PR straight to the base branch." };
        var command = new Command("settings", "Show the pool settings, or change them with the options.") { unattended, concurrency, master, maxRuns, stopAt, integration };
        command.SetAction(async (parse, _) =>
        {
            var target = options.Resolve(parse);
            var service = new ProjectSettingsService(target.RepoRoot, target.DataFolder);
            var change = new JsonObject();
            var poolChange = new JsonObject();
            if (parse.GetValue(unattended) is { } u) { poolChange["unattended"] = u; }
            if (parse.GetValue(concurrency) is { } c) { poolChange["concurrency"] = c; }
            if (parse.GetValue(master) is { } m) { poolChange["master"] = new JsonObject { ["enabled"] = m }; }
            var budget = new JsonObject();
            if (parse.GetValue(maxRuns) is { } runs) { budget["maxAgentRuns"] = runs; }
            if (parse.GetValue(stopAt) is { } s) { budget["stopAtUsagePercent"] = s; }
            if (budget.Count > 0) { poolChange["budget"] = budget; }

            if (parse.GetValue(integration) is { } i) { poolChange["integration"] = new JsonObject { ["enabled"] = i }; }

            try
            {
                var view = poolChange.Count > 0 ? service.Save(change.AddPool(poolChange)) : service.Read();
                var pool = view.Config.Pool;
                await context.Out.WriteLineAsync(poolChange.Count > 0 ? "Saved." : "Pool settings:").ConfigureAwait(false);
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(pool, ConfigLoader.JsonOptions)).ConfigureAwait(false);
                await context.Out.WriteLineAsync($"Note: budget.stopAtUsagePercent ({pool.Budget.StopAtUsagePercent}) is not active: no usage source is connected, so the usage stop does nothing.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }
            catch (SettingsInvalidException ex)
            {
                await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
                return ExitCodes.Failure;
            }
        });
        return command;
    }

    private static JsonObject AddPool(this JsonObject root, JsonObject pool)
    {
        root["pool"] = pool;
        return root;
    }

    // ---------- status, resume ----------

    private static Command Status(ProjectOptions options, CliContext context)
    {
        var json = Json();
        var command = new Command("status", "Who is working on what, what waits and why, the pause, parked tasks and the master's decisions.") { json };
        command.SetAction(async (parse, _) =>
        {
            var target = options.Resolve(parse);
            var (project, workspace) = target.RequireRegistered();
            var state = new PoolStateStore(workspace, project.Key) { ProcessStartedAt = context.ProcessStartedAt ?? PoolStateStore.ReadProcessStart };
            state.ReleaseDead(TimeProvider.System.GetUtcNow(), PoolStateStore.DefaultStaleAfter, context.IsProcessAlive ?? ProjectRunLock.IsAlive, Environment.ProcessId);
            var slots = state.Slots().ToList();
            // A task in the pool with no slot row (put back by "pool unpark" before the run wrote one) still gets a row.
            foreach (var entry in new PoolService(workspace, project.Key).List())
            {
                if (slots.All(s => s.WorkItemId != entry.WorkItemId))
                {
                    slots.Add(new PoolSlot(entry.WorkItemId, "queued", "queued, waiting for a slot", entry.AddedAt));
                }
            }

            var pause = state.CurrentPause();
            var parked = state.Parked();
            var decisions = state.Decisions(10);
            var release = new PoolRunEventStore(workspace, project.Key).LatestRunRelease();
            // A pool that is not running is told apart from one that runs with nothing to do.
            var isAlive = context.IsProcessAlive ?? ProjectRunLock.IsAlive;
            var runAlive = state.IsRunAlive(TimeProvider.System.GetUtcNow(), PoolStateStore.DefaultStaleAfter, isAlive, Environment.ProcessId);
            var lastBeat = state.LastHeartbeat();
            var waiting = runAlive ? [] : new PoolService(workspace, project.Key).List().Select(e => e.AddedAt).ToList();
            var noRunLine = PoolNoRun.Line(waiting.Count, waiting.Count == 0 ? null : waiting.Min());
            var oldBeat = runAlive ? state.LiveWithOldBeat(TimeProvider.System.GetUtcNow(), PoolStateStore.DefaultStaleAfter, isAlive, Environment.ProcessId) : null;
            var runStart = new PoolRunEventStore(workspace, project.Key).LatestOfKind(PoolRunEvent.Start)?.At;
            var settingsChanged = PoolSettingsNotice.ChangedAfterStart(runAlive, runStart, ConfigLoader.ConfigPath(target.RepoRoot, target.DataFolder));
            var run = new { alive = runAlive, heartbeatOld = oldBeat is not null, lastHeartbeat = lastBeat?.At, pid = lastBeat?.Pid, note = noRunLine, settingsChangedAfterStart = settingsChanged };
            if (parse.GetValue(json))
            {
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(new { release, run, slots, pause, parked, decisions }, JsonOut)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            var beatText = lastBeat is { } beat ? $"last heartbeat {beat.At.ToLocalTime():yyyy-MM-dd HH:mm:ss}" : "no heartbeat recorded";
            await context.Out.WriteLineAsync(oldBeat is { } old
                ? $"Pool run: {PoolStateStore.LiveWithOldBeatText(old.Pid, old.At)}. Its tasks are left alone; stop the process to start a new run."
                : runAlive
                ? slots.Any(s => s.State == "running")
                    ? $"Pool run: running, {beatText}."
                    : $"Pool run: running with no work in a slot, {beatText}."
                : $"Pool run: not running, {beatText}.").ConfigureAwait(false);
            if (noRunLine is not null)
            {
                await context.Out.WriteLineAsync(noRunLine).ConfigureAwait(false);
            }

            if (settingsChanged)
            {
                await context.Out.WriteLineAsync("Note: " + PoolSettingsNotice.Text).ConfigureAwait(false);
            }

            await context.Out.WriteLineAsync(pause is null ? "Not paused." : $"Paused: {pause.Reason}" + (pause.RetryAt is { } at ? $" (retry after {at.ToLocalTime():yyyy-MM-dd HH:mm})" : string.Empty)).ConfigureAwait(false);
            if (release is not null)
            {
                await context.Out.WriteLineAsync($"Release of the latest run: {release}").ConfigureAwait(false);
            }

            // A waiting task shows how long it has waited, from the idle interval the pool keeps.
            var idle = state.TaskIdle().ToDictionary(i => i.WorkItemId, i => i.Since, StringComparer.Ordinal);
            // ADR 0270: an urgent task says so in words.
            var urgentIds = new PoolService(workspace, project.Key).List().Where(e => e.Urgent).Select(e => e.WorkItemId).ToHashSet(StringComparer.Ordinal);
            // ADR 0272: a task in the merge gate holds no slot (pool.maxTasksInFlight); it is listed apart, after the slots.
            var inGate = slots.Where(s => s.InGate).ToList();
            var listed = slots.Where(s => !s.InGate).Concat(inGate).ToList();
            var gateHeadingAt = inGate.Count == 0 ? null : inGate[0].WorkItemId;
            foreach (var slot in listed)
            {
                if (slot.WorkItemId == gateHeadingAt)
                {
                    await context.Out.WriteLineAsync($"In the gate, no slot ({inGate.Count}):").ConfigureAwait(false);
                }

                var doing = PoolSlotText.Describe(slot, TimeProvider.System.GetUtcNow());
                if (doing is null && slot.State == "waiting")
                {
                    doing = PoolWaitDiagnostics.Waited(idle.TryGetValue(slot.WorkItemId, out var since) ? since : slot.Since, TimeProvider.System.GetUtcNow());
                }

                await context.Out.WriteLineAsync($"{slot.WorkItemId,-8} {slot.State,-8} {slot.Detail}" + (doing is null ? string.Empty : $"  [{doing}]") + (urgentIds.Contains(slot.WorkItemId) ? "  (urgent)" : string.Empty)).ConfigureAwait(false);
            }

            await context.Out.WriteLineAsync($"Parked: {parked.Count}. Master decisions: {state.Decisions().Count} (undone by a person: {state.RevertedCount()}).").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command Pause(ProjectOptions options, CliContext context)
    {
        var now = new Option<bool>("--now") { Description = "Also stop the tasks already running. Their work is saved and the next run goes on from it." };
        var command = new Command("pause", "Pause the pool: no new task starts, started ones finish (with --now they stop at once). 'pool resume' lifts it.") { now };
        command.SetAction(async (parse, _) =>
        {
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var state = new PoolStateStore(workspace, project.Key);
            var stopRunning = parse.GetValue(now);
            if (state.PauseByPerson(TimeProvider.System.GetUtcNow(), stopRunning))
            {
                var what = stopRunning
                    ? "A running pool stops its agents within seconds, saves their work and ends."
                    : "Tasks already started finish; no new task starts.";
                await context.Out.WriteLineAsync($"The pool is paused. {what} Run 'autopilot pool resume' to continue.").ConfigureAwait(false);
            }
            else
            {
                var pause = state.CurrentPause();
                await context.Out.WriteLineAsync($"The pool is already paused: {pause?.Reason}. Run 'autopilot pool resume' to lift it.").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command Resume(ProjectOptions options, CliContext context)
    {
        var command = new Command("resume", "Lift the pause of the pool (after an infrastructure failure or a used-up budget).");
        command.SetAction(async (parse, _) =>
        {
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            await context.Out.WriteLineAsync(new PoolStateStore(workspace, project.Key).Resume() ? "The pool is no longer paused." : "The pool was not paused.").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return command;
    }

    // ---------- decisions ----------

    private static Command Decisions(ProjectOptions options, CliContext context)
    {
        var json = Json();
        var command = new Command("decisions", "What the pool master decided, newest first.") { json };
        command.SetAction(async (parse, _) =>
        {
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var decisions = new PoolStateStore(workspace, project.Key).Decisions();
            if (parse.GetValue(json))
            {
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(decisions, JsonOut)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            if (decisions.Count == 0)
            {
                await context.Out.WriteLineAsync("The pool master has not decided anything yet.").ConfigureAwait(false);
            }

            foreach (var d in decisions)
            {
                await context.Out.WriteLineAsync($"{d.Id,4}  task {d.WorkItemId,-6} {d.Kind,-8} {(d.RevertedAt is null ? string.Empty : "[undone] ")}{d.Answer}  (why: {d.Reason})").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });

        var id = new Argument<long>("decision-id") { Description = "Id from 'pool decisions'." };
        var revert = new Command("revert", "Undo a decision of the master: its answer is taken out of the task and the task goes back into the pool.") { id };
        revert.SetAction(async (parse, ct) =>
        {
            var target = options.Resolve(parse);
            var (project, workspace) = target.RequireRegistered();
            var state = new PoolStateStore(workspace, project.Key);
            var decision = state.Decision(parse.GetRequiredValue(id));
            if (decision is null || decision.RevertedAt is not null)
            {
                await context.Error.WriteLineAsync("There is no such decision, or it was already undone.").ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            // The same undo as the web UI: a put-back parks the task again, an answer leaves the task.
            if (!SelfAnsweredAudit.Undo(state, new PoolService(workspace, project.Key), target.LocalTasks, decision.Id, "person", TimeProvider.System.GetUtcNow(), new TriageStore(target.RepoRoot, target.DataFolder)))
            {
                await context.Error.WriteLineAsync($"Task {decision.WorkItemId} runs now, so its put-back cannot be undone. Pause the pool first.").ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            await context.Out.WriteLineAsync(decision.OutsidePool
                ? $"Undone. The question of task {decision.WorkItemId} is back in the Inbox. The task is not added to the pool."
                : decision.Kind == DecisionKinds.PutBack
                ? $"Undone. Task {decision.WorkItemId} is parked again."
                : decision.Kind == DecisionKinds.BudgetEnd
                    ? $"Undone. Task {decision.WorkItemId} is back in the pool with a fresh budget."
                : decision.Kind == DecisionKinds.Signal
                    ? $"Undone. What the master did about the task signal of task {decision.WorkItemId} is taken back."
                : decision.SelfAnsweredForHuman
                    ? $"Undone. Task {decision.WorkItemId} is parked for your answer."
                    : $"Undone. Task {decision.WorkItemId} is back in the pool; triage it again before the next run.").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        command.Subcommands.Add(revert);
        return command;
    }

    // ---------- parked ----------

    private static Command Parked(ProjectOptions options, CliContext context)
    {
        var json = Json();
        var command = new Command("parked", "Tasks the pool left for a person, with the reason.") { json };
        command.SetAction(async (parse, _) =>
        {
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var state = new PoolStateStore(workspace, project.Key);
            var parked = state.Parked();
            var decisions = state.Decisions(1000);
            // Why each task is still here although the master answered it (null when it never did).
            MasterAnswerDiagnosis? Master(ParkedTask p) => MasterAnswerDiagnoses.For(p.WorkItemId, decisions, p.Reason, null);
            if (parse.GetValue(json))
            {
                var rows = parked.Select(p => new { p.WorkItemId, p.Category, p.Reason, p.ParkedAt, Master = Master(p) });
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(rows, JsonOut)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            if (parked.Count == 0)
            {
                await context.Out.WriteLineAsync("Nothing is parked.").ConfigureAwait(false);
            }

            foreach (var p in parked)
            {
                await context.Out.WriteLineAsync($"{p.WorkItemId,-8} {p.Category ?? "-",-12} {p.Reason}").ConfigureAwait(false);
                if (Master(p) is { } master)
                {
                    await context.Out.WriteLineAsync($"{string.Empty,-21} {MasterAnswerDiagnoses.Line(master)}").ConfigureAwait(false);
                }
            }

            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command Unpark(ProjectOptions options, CliContext context)
    {
        var id = new Argument<string>("id") { Description = "Work item id." };
        var note = new Option<string?>("--note") { Description = "A note for the agent, stored as a comment of the task like \"Retry with a note\" in the Inbox." };
        var command = new Command("unpark", "Take a task off the parked list and put it back at the end of the pool. " + ParkedEndings.CommentsGivenToAgent + " (Not for a task that comes from a tracker: its comments stay untrusted text.) To send it back, comment on it first (autopilot task comment) or give --note.") { id, note };
        command.SetAction(async (parse, _) =>
        {
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var taskId = parse.GetRequiredValue(id);
            var result = PoolUnpark.Run(workspace, project.Key, taskId, parse.GetValue(note), LocalTaskService.DefaultAuthor());
            await context.Out.WriteLineAsync(result.Message(taskId)).ConfigureAwait(false);
            return result.Unparked ? ExitCodes.Ok : ExitCodes.Failure;
        });
        return command;
    }

    /// <summary>
    /// Person-only (ADR 0242): approves the assertion changes the gate held a parked task for, as the Inbox button does. It is on no
    /// agent allow-list, and it is a direct child of <c>pool</c>, not of <c>pool parked</c> or <c>pool decisions</c>.
    /// </summary>
    private static Command ApproveAssertions(ProjectOptions options, CliContext context)
    {
        var id = new Argument<string>("id") { Description = "Work item id of the parked task." };
        var command = new Command("approve-assertions", "Person only: approve the changed assertions of existing tests that the gate held a parked task for, and put the task back at the gate.") { id };
        command.SetAction(async (parse, _) =>
        {
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var taskId = parse.GetRequiredValue(id);
            var tasks = new Autopilot.Core.Tasks.LocalTaskService(workspace, project.Key);
            var state = new PoolStateStore(workspace, project.Key);
            var approvals = new Autopilot.Core.Gate.AssertionApprovalStore(workspace.ProjectFolder(project.Key));
            // A tracker project's run is made with the tracker id, so that is the id the task is parked and held under.
            var found = tasks.FindByExternalId(taskId)
                ?? (Autopilot.Core.Tasks.LocalTaskService.TryParseNumber(taskId, out var parsed) ? tasks.Get(parsed) : null);
            if (found is null)
            {
                await context.Out.WriteLineAsync($"There is no task {taskId}.").ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            var number = found.Number;
            var parkedIds = state.Parked().Select(p => p.WorkItemId).ToHashSet(StringComparer.Ordinal);
            taskId = new[] { taskId, found.ExternalId, number.ToString(System.Globalization.CultureInfo.InvariantCulture) }
                .FirstOrDefault(c => c is not null && parkedIds.Contains(c)) ?? taskId;
            if (!parkedIds.Contains(taskId))
            {
                await context.Out.WriteLineAsync($"Task {taskId} is not parked; nothing was approved.").ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            var held = approvals.Pending(taskId);
            if (held is null)
            {
                await context.Out.WriteLineAsync($"Task {taskId} has no assertion changes waiting for approval; nothing was approved. Removed test methods, added skip markers and deleted test files cannot be approved.").ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            ParkedEndings.ApproveAssertionChanges(tasks, state, new PoolService(workspace, project.Key), approvals, number, taskId, Autopilot.Core.Tasks.LocalTaskService.DefaultAuthor(), TimeProvider.System.GetUtcNow());
            await context.Out.WriteLineAsync($"Approved the assertion changes of task {taskId}; it is back at the gate:").ConfigureAwait(false);
            foreach (var change in held.Changes)
            {
                await context.Out.WriteLineAsync($"- {change.File}: {change.Old}{(change.New.Length == 0 ? " (removed)" : " -> " + change.New)}{change.Place}").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        return command;
    }

    // ---------- integration ----------

    private static Command IntegrationCommand(ProjectOptions options, CliContext context)
    {
        var json = Json();
        var release = new Option<string?>("--release") { Description = "Work with the integration branch of this release. Without it, or with \"none\": the project's own branch.", Recursive = true };
        var command = new Command("integration", "The integration branch: where task PRs go. Shows the branch and what the pool merged into it.") { json, release };
        command.SetAction(async (parse, ct) =>
        {
            var service = await ServiceAsync(options, parse, release, ct).ConfigureAwait(false);
            var info = service.Info();
            if (parse.GetValue(json))
            {
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(info, JsonOut)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            if (!info.Enabled)
            {
                await context.Out.WriteLineAsync("Integration is switched off: task PRs go straight to the base branch.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            await context.Out.WriteLineAsync(info.Branch is null
                ? $"No integration branch yet. The next pool run creates one from {info.BaseBranch}."
                : $"Branch {info.Branch} (final PR into {info.BaseBranch}), {info.Merges.Count} task(s) merged." + (info.FinalPrUrl is null ? string.Empty : $" Final PR: {info.FinalPrUrl}")).ConfigureAwait(false);
            foreach (var m in info.Merges)
            {
                await context.Out.WriteLineAsync($"  task {m.WorkItemId} ({m.TaskBranch}) at {m.MergedAt.ToLocalTime():yyyy-MM-dd HH:mm}").ConfigureAwait(false);
            }

            if (info.Branch is not null && await service.RemoteStateAsync(ct).ConfigureAwait(false) is { InSync: false } remoteState)
            {
                await context.Out.WriteLineAsync("Warning: " + remoteState.Message).ConfigureAwait(false);
            }

            if (parse.GetValue(release) is null)
            {
                var (project, workspace) = options.Resolve(parse).RequireRegistered();
                foreach (var r in IntegrationService.StoredReleases(workspace, project.Key))
                {
                    await context.Out.WriteLineAsync($"Release {r.Release}: branch {r.Branch} (final PR into {r.BaseBranch}). See it with --release \"{r.Release}\".").ConfigureAwait(false);
                }
            }

            return ExitCodes.Ok;
        });

        var pr = new Command("pr", "Push the integration branch and open the final PR into the base branch, as a draft unless publisher.draft is false (needs the gh program). Autopilot never merges on its own: a person reviews it (\"review\") and triggers the merge (\"merge\"), which is bound to the reviewed commit.");
        pr.SetAction(async (parse, ct) =>
        {
            var service = await ServiceAsync(options, parse, release, ct).ConfigureAwait(false);
            try
            {
                var url = await service.OpenFinalPrAsync(null, ct).ConfigureAwait(false);
                await context.Out.WriteLineAsync($"{(service.Info().Draft ? "Draft PR" : "PR")}: {url}").ConfigureAwait(false);
                return ExitCodes.Ok;
            }
            catch (GitException ex)
            {
                await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
                return ExitCodes.Failure;
            }
        });
        command.Subcommands.Add(pr);

        var review = new Command("review", "Record the current head commit of the integration branch (and final PR) as the one you review, and print it. The merge is bound to this commit.");
        review.SetAction(async (parse, ct) =>
        {
            var service = await ServiceAsync(options, parse, release, ct).ConfigureAwait(false);
            try
            {
                var sha = await service.RecordReviewAsync(context.IntegrationRun, ct).ConfigureAwait(false);
                await context.Out.WriteLineAsync($"Reviewing commit {sha}. Look at the final PR at this commit, then run \"pool integration merge\".").ConfigureAwait(false);
                return ExitCodes.Ok;
            }
            catch (GitException ex)
            {
                await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
                return ExitCodes.Failure;
            }
        });
        command.Subcommands.Add(review);

        var merge = new Command("merge", "Merge the final PR with gh, only if its head is still the commit you reviewed (gh pr merge --match-head-commit). Refuses when anything changed since the review.");
        merge.SetAction(async (parse, ct) =>
        {
            var service = await ServiceAsync(options, parse, release, ct).ConfigureAwait(false);
            try
            {
                var result = await service.MergeFinalPrAsync(context.IntegrationRun, ct).ConfigureAwait(false);
                await (result.Merged ? context.Out : context.Error).WriteLineAsync(result.Message).ConfigureAwait(false);
                if (result.Merged)
                {
                    // ADR 0110, section 4: right after the final merge, fetch the base and close what reached it (no agent run).
                    await ReleasedCheckHost.RunAsync(context, options.Resolve(parse), force: true, ct).ConfigureAwait(false);
                }

                return result.Merged ? ExitCodes.Ok : ExitCodes.Failure;
            }
            catch (GitException ex)
            {
                await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
                return ExitCodes.Failure;
            }
        });
        command.Subcommands.Add(merge);

        var fresh = new Command("new", "Forget the current integration branch (it stays in git); the next pool run starts a new one from the base branch. A running pool switches at its next merge.");
        fresh.SetAction(async (parse, ct) =>
        {
            var service = await ServiceAsync(options, parse, release, ct).ConfigureAwait(false);
            var forgot = service.StartNew();
            await context.Out.WriteLineAsync(forgot ? "The next pool run starts a new integration branch." : "There was no integration branch.").ConfigureAwait(false);
            if (forgot)
            {
                await context.Out.WriteLineAsync("A pool that is running now switches to the new integration branch at its next merge; it does not need to be started again.").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        command.Subcommands.Add(fresh);

        var catchUp = new Command("catch-up", "Merge the base branch into the integration branch with the usual build and test check; the branch moves only when the check passes. Use it when \"pool run\", triage or doctor warn that the branch is behind its base.");
        catchUp.SetAction(async (parse, ct) =>
        {
            var service = await ServiceAsync(options, parse, release, ct).ConfigureAwait(false);
            try
            {
                var result = await service.CatchUpAsync(ct).ConfigureAwait(false);
                await (result.Merged ? context.Out : context.Error).WriteLineAsync(result.Message).ConfigureAwait(false);
                return result.Merged ? ExitCodes.Ok : ExitCodes.Failure;
            }
            catch (GitException ex)
            {
                await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
                return ExitCodes.Failure;
            }
        });
        command.Subcommands.Add(catchUp);

        var feedback = new Command("feedback", "Read the open final PR once and turn review comments from the authors in pullRequests.feedback.allowedAuthors, and red checks, into Inbox tasks (ADR 0200). Off until pullRequests.feedback.enabled is true. It never merges, approves or resolves anything.");
        feedback.SetAction(async (parse, ct) =>
        {
            var target = options.Resolve(parse);
            var service = await ServiceAsync(options, parse, release, ct).ConfigureAwait(false);
            var settings = ConfigLoader.Load(target.RepoRoot, target.DataFolder).PullRequests.Feedback;
            if (!settings.Enabled)
            {
                await context.Out.WriteLineAsync("Pull request feedback is off (pullRequests.feedback.enabled is false).").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            if (target.LocalTasks is not { } local)
            {
                await context.Error.WriteLineAsync("This project keeps its tasks in a tracker, so pull request feedback does not apply.").ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            var integration = service.Info();
            if (!PrFeedbackService.TryParsePullRequest(integration.FinalPrUrl, out var repository, out var number))
            {
                await context.Out.WriteLineAsync("There is no open GitHub final PR to read. Open it with \"pool integration pr\".").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            IReadOnlyList<string> carried = [.. integration.Merges.Select(m => m.WorkItemId)];
            var report = await new PrFeedbackService(local, context.PrFeedbackGateway ?? new GhCliPrFeedbackGateway(), carried).RunAsync(settings, repository, number, ct).ConfigureAwait(false);
            await context.Out.WriteLineAsync(report.Summary).ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        command.Subcommands.Add(feedback);
        return command;
    }

    private static async Task<IntegrationService> ServiceAsync(ProjectOptions options, ParseResult parse, Option<string?> release, CancellationToken ct)
    {
        var target = options.Resolve(parse);
        var (project, workspace) = target.RequireRegistered();
        var config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
        var repoRoot = await GitClient.FindRepositoryRootAsync(target.RepoRoot, ct).ConfigureAwait(false) ?? target.RepoRoot;
        var name = parse.GetValue(release);
        return IntegrationService.ForRelease(workspace, project.Key, new GitClient(repoRoot), config, GitClient.DefaultWorktreeRoot(repoRoot), name)
            ?? throw new UsageException($"--release \"{name}\" is not a defined release and has no integration branch.");
    }
}
