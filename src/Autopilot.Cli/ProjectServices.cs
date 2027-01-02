using Autopilot.Cli.Commands;
using Autopilot.AzureDevOps;
using Autopilot.Core.PullRequests;
using Autopilot.ClaudeCode;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Diagnostics;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Roles;
using Autopilot.Core.Tasks;
using Autopilot.Diagnostics;

namespace Autopilot.Cli;

/// <summary>Builds the pipeline for a project from its config. Fails with a readable message.</summary>
public static class ProjectServices
{
    /// <summary>The value of <c>--source</c> that reads <c>.autopilot/tasks/</c> for one run.</summary>
    public const string LocalSource = "local";

    /// <summary>
    /// Builds the pipeline. <paramref name="source"/> "local" reads the work items from
    /// <c>.autopilot/tasks/</c> for this run whatever <c>modules.workItems</c> says, and then drafts stay
    /// local bundles too, so a local task id is never linked to an unrelated remote work item.
    /// </summary>
    public static async Task<AutopilotPipeline> CreatePipelineAsync(string projectRoot, CliContext context, CancellationToken ct, string? source = null, string? dataFolder = null, LocalTaskService? tasks = null, Func<AutopilotConfig, AutopilotConfig>? adjustConfig = null, Func<string, IDisposable>? acquireTriageLock = null, Func<IWorkItemSource, IWorkItemSource>? wrapItems = null, bool noPublish = false, bool announceDraft = false, bool readTaskRelease = false, LocalTaskService? trackerCopies = null, Func<AutopilotPipelineOptions, AutopilotPipelineOptions>? adjustOptions = null)
    {
        AutopilotConfig config;
        try
        {
            config = ConfigLoader.Load(projectRoot, dataFolder);
        }
        catch (ConfigException ex)
        {
            throw new ProjectSetupException(ex.Message);
        }

        var problems = tasks is null
            ? ConfigLoader.Validate(config)
            : ConfigLoader.Validate(config, tasks.ProjectKey, new Autopilot.Core.Workspace.ProjectRegistry(tasks.Workspace).List().Select(p => p.Key).ToList());
        if (problems.Count > 0)
        {
            throw new ProjectSetupException(
                $"The settings in {ConfigLoader.ConfigPath(projectRoot, dataFolder)} have problems:" + Environment.NewLine
                + string.Join(Environment.NewLine, problems.Select(p => "  - " + p)) + Environment.NewLine
                + "Run 'autopilot doctor' for a full check.");
        }

        // A pool run builds on the integration branch: the caller swaps the base branch before anything reads it.
        config = adjustConfig?.Invoke(config) ?? config;

        var repoRoot = await GitClient.FindRepositoryRootAsync(projectRoot, ct).ConfigureAwait(false)
            ?? throw new ProjectSetupException($"{projectRoot} is not in a git repository. Run 'git init' and commit your code first.");

        var diagnosticsServer = DiagnosticsServerFor(projectRoot, config, dataFolder);
        var git = GitClient.ForConfig(repoRoot, config);
        var worktreeRoot = context.WorktreeRoot ?? GitClient.DefaultWorktreeRoot(repoRoot);
        var localSource = string.Equals(source, LocalSource, StringComparison.OrdinalIgnoreCase);
        if (localSource && !announceDraft && !string.Equals(config.Modules.WorkItems.Type, LocalSource, StringComparison.OrdinalIgnoreCase))
        {
            await context.Out.WriteLineAsync(
                $"--source local: work items come from .autopilot/tasks/ for this run (modules.workItems is \"{config.Modules.WorkItems.Type}\"); drafts are local bundles only.").ConfigureAwait(false);
        }

        var (workItems, publisher) = SelectModules(projectRoot, config, dataFolder, tasks, localSource, noPublish, context.AzureDevOps);
        if (announceDraft)
        {
            await context.Out.WriteLineAsync(DraftDestination(config, localSource, noPublish)).ConfigureAwait(false);
        }

        var built = new AutopilotPipelineOptions
        {
            ProjectRoot = projectRoot,
            DataFolder = dataFolder,
            Config = config,
            RerunUnchangedFix = true,
            WorkItems = wrapItems?.Invoke(workItems) ?? workItems,
            Publisher = publisher,
            // ADR 0261: a task of the HTTP task source goes on only while this machine holds its claim.
            ConfirmClaim = tasks is null ? null : (id, token) => new Autopilot.Core.Intake.SourceClaimGuard(tasks, context.TaskSourceClient)
                .ConfirmAsync(id, context.Out.WriteLine, wait: true, token),
            Runner = CreateRunner(context, config, projectRoot, dataFolder, tasks?.Workspace),
            SignIns = tasks is null ? null : new Autopilot.Core.Workspace.ClaudeSignInRotation(tasks.Workspace),
            ModelSelection = context.ModelSelection,
            Git = git,
            Facts = context.FactsCollectorFactory?.Invoke(config) ?? CreateFacts(git, config, worktreeRoot, projectRoot, dataFolder, tasks?.Workspace),
            WorktreeRoot = worktreeRoot,
            EvaluateGate = context.EvaluateGate ?? MergeGate.Evaluate,
            GateStepTimesFile = (tasks is null ? dataFolder : tasks.Workspace.ProjectFolder(tasks.ProjectKey)) is { } timesFolder ? Path.Combine(timesFolder, "gate-step-times.json") : null,
            OnBaseRed = tasks is null ? null : (red, taskId) =>
            {
                var store = new BaseRedStore(tasks.Workspace.ProjectFolder(tasks.ProjectKey));
                if (red is null)
                {
                    store.ClearAll();
                }
                else
                {
                    store.Raise(red, taskId, TimeProvider.System.GetUtcNow());
                }
            },
            OnFlaky = tasks is null ? null : (names, taskId) => RecordFlaky(tasks, names, taskId),
            // A tracker project has no local tasks of its own, but a person approves its held changes in Autopilot too.
            // Not with "--source local": the id of a task file is no id of the tracker.
            AssertionApprovals = (tasks ?? (localSource ? null : trackerCopies)) is { } registered ? new AssertionApprovalStore(registered.Workspace.ProjectFolder(registered.ProjectKey)) : null,
            Log = context.Out,
            DiagnosticsServer = diagnosticsServer,
            AdrNumbers = tasks is null ? null : new AdrNumberCli(tasks.ProjectKey, AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), tasks.Workspace.Root),
            ProjectKey = tasks?.ProjectKey,
            AcquireTriageLock = acquireTriageLock,
            AutopilotMode = tasks is null ? null : () => Autopilot.Core.Pool.IntakePoolReview.Active(config.Pool, new Autopilot.Core.Pool.PoolStateStore(tasks.Workspace, tasks.ProjectKey)),
            ReadTaskRelease = readTaskRelease,
            TrustedSites = tasks is null ? null : new Autopilot.Core.Net.TrustedSiteStore(tasks.Workspace, tasks.ProjectKey),
            GoalChecks = tasks?.GoalChecks,
            SaveSpec = tasks is null ? null : (id, spec, _) => SaveSpec(tasks, id, spec),
            LogOnTask = tasks is null ? null : (id, summary, detail, _) => LogOnTask(tasks, id, summary, detail),
            PrepareRelated = tasks is not null && config.Related.Count > 0
                ? (warn, token) => RelatedRepositories.PrepareAsync(tasks.Workspace, tasks.ProjectKey, config.Related, warn, token)
                : null,
            DependencyTasks = tasks ?? trackerCopies,
            EarlierQuestions = (tasks ?? trackerCopies) is not { } answerTasks ? null
                : workItems is LocalTaskWorkItemSource ? id => EarlierQuestionsOf(answerTasks, id)
                : id => TrackerEarlierQuestionsOf(answerTasks, new TriageStore(projectRoot, dataFolder), id),
            LocalAnswers = (tasks ?? trackerCopies) is { } copies && workItems is not LocalTaskWorkItemSource ? id => LocalAnswersOf(copies, id) : null,
            PersonNotes = tasks is not null && workItems is LocalTaskWorkItemSource ? id => PersonNotesOf(tasks, id) : null,
            // Task files keep no comments. Any other source without a store is not wired: null, and a security task is held.
            PersonCommented = (tasks ?? trackerCopies) is { } commented ? id => PersonCommentedOn(commented, workItems is LocalTaskWorkItemSource, id)
                : workItems is LocalWorkItemSource ? _ => false : null,
        };
        return new AutopilotPipeline(adjustOptions?.Invoke(built) ?? built);
    }

    /// <summary>
    /// The local copies of a tracker project's items: they carry the answers and comments a person gave in Autopilot. Null for a
    /// project with its own tasks and for a folder without a workspace. Every command that builds a pipeline passes it.
    /// </summary>
    public static LocalTaskService? TrackerCopiesOf(ProjectTarget target) =>
        target.LocalTasks is null && target.Project is { } project && target.Workspace is { } workspace ? new LocalTaskService(workspace, project.Key) : null;

    /// <summary>
    /// Counts a gate run with flaky passes per test and files one task for a test that reached the threshold, none while an
    /// earlier one for it is open (ADR 0189). Never fails the run: a store or task error is left out.
    /// </summary>
    public static IReadOnlyList<string> RecordFlaky(LocalTaskService tasks, IReadOnlyList<string> names, string taskId)
    {
        // ADR 0261: with the HTTP task source no task is made only in Autopilot, so the runs are counted and no fix task is filed.
        var fromSource = Autopilot.Core.Intake.SourceTaskCreator.ActiveFor(tasks) is not null;
        try
        {
            var store = new FlakyTestStore(tasks.Workspace.ProjectFolder(tasks.ProjectKey));
            return store.Record(names, taskId, TimeProvider.System.GetUtcNow(),
                id => int.TryParse(id, out var number) && tasks.Get(number) is { Closed: false },
                test => fromSource ? null : tasks.Add(
                    $"fix(tests): make the flaky test {test} stable",
                    $"The gate saw `{test}` fail and pass only when it was run again alone in {FlakyTestStore.Threshold} runs (ADR 0161, ADR 0189). "
                    + "Find why it is not stable (a race, a shared file or port, a time limit) and fix the test or the code it runs. Do not skip it.",
                    // A finding of the run of a labelled task (ADR 0312).
                    DerivedSecurityLabel.For(int.TryParse(taskId, out var source) ? tasks.Get(source)?.Labels : null, ["flaky-test"])).Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>
    /// The work items and the publisher of one run. They are chosen independently: <paramref name="localSource"/> reads
    /// the local tasks (and keeps drafts local, so a local id is never linked to a remote item); <paramref name="noPublish"/>
    /// only keeps the draft local and leaves the source of the items as the settings say.
    /// </summary>
    public static (IWorkItemSource WorkItems, IPublisher Publisher) SelectModules(string projectRoot, AutopilotConfig config, string? dataFolder, LocalTaskService? tasks, bool localSource, bool noPublish, AzureDevOpsModuleOptions? adoOptions = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (localSource)
        {
            return CreateLocalModules(projectRoot, dataFolder, tasks);
        }

        if (!noPublish)
        {
            return CreateModules(projectRoot, config, dataFolder, tasks, adoOptions: adoOptions);
        }

        // The tracker publisher is not even built, so a missing publisher token cannot stop a run that publishes nothing.
        var keepLocal = config with { Modules = config.Modules with { Publisher = new ModuleConfig { Type = LocalSource } } };
        return CreateModules(projectRoot, keepLocal, dataFolder, tasks, adoOptions: adoOptions);
    }

    /// <summary>The one line printed before an implement run: where the draft goes.</summary>
    public static string DraftDestination(AutopilotConfig config, bool localSource, bool noPublish)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (localSource || noPublish)
        {
            return $"The draft stays local (a bundle under .autopilot/), nothing is published ({(localSource ? "--source local" : "--no-publish")}).";
        }

        var type = config.Modules.Publisher.Type;
        return string.Equals(type, LocalSource, StringComparison.OrdinalIgnoreCase) || string.Equals(type, "none", StringComparison.OrdinalIgnoreCase)
            ? "The draft stays local (a bundle under .autopilot/); modules.publisher is local."
            : $"The draft goes to the {type} publisher when the gate passes (use --no-publish to keep it local).";
    }

    /// <summary>Appends a line to the history of a local task (a re-plan of its slices). Anything but a task number is left alone.</summary>
    private static Task LogOnTask(LocalTaskService tasks, string id, string summary, string? detail)
    {
        if (int.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) && tasks.Get(number) is not null)
        {
            tasks.AppendHistory(number, LocalTaskService.HistoryKind.Updated, summary, detail);
        }

        return Task.CompletedTask;
    }

    /// <summary>Writes the Spec section into the stored text of a local task (the existing task update). Anything but a task number is left alone.</summary>
    private static Task SaveSpec(LocalTaskService tasks, string id, Autopilot.Core.Spec.SpecContent spec)
    {
        if (int.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number)
            && tasks.Get(number) is { } stored)
        {
            tasks.Update(number, null, Autopilot.Core.Spec.SpecSection.Write(stored.Body, spec), "autopilot");
        }

        return Task.CompletedTask;
    }

    // The questions triage asked on a workspace task and the answers it got (D-069).
    private static IReadOnlyList<TaskQuestion> EarlierQuestionsOf(LocalTaskService tasks, string id) =>
        LocalTaskService.TryParseNumber(id, out var number) && tasks.Show(number) is { } detail
            ? EarlierAnswers.Questions(detail.History, detail.Comments)
            : [];

    /// <summary>
    /// The answered question of a tracker copy: its stored needs-human triage (the reason) and the newest "Answer to the triage
    /// question" comment on the copy. The copy keeps no triage history, so the stored triage is the question; once the question
    /// came back after the answer, the same stored question still pairs with that answer.
    /// </summary>
    public static IReadOnlyList<TaskQuestion> TrackerEarlierQuestionsOf(LocalTaskService tasks, TriageStore store, string id)
    {
        if (tasks.FindByExternalId(id) is not { } copy || tasks.Show(copy.Number) is not { } detail)
        {
            return [];
        }

        var record = store.LoadRecordAsync(id, CancellationToken.None).GetAwaiter().GetResult();
        if (record?.Result is not { Label: TriageLabel.NeedsHuman } stored || string.IsNullOrWhiteSpace(stored.Reason))
        {
            return [];
        }

        var answer = detail.Comments.Where(c => c.Body.StartsWith(EarlierAnswers.AnswerPrefix, StringComparison.Ordinal))
            .OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id).FirstOrDefault();
        if (answer is null)
        {
            return [];
        }

        var text = answer.Body[EarlierAnswers.AnswerPrefix.Length..].Trim();

        // The stored question must be the one answered: the answer is newer than it, or its chosen option is one the question offers
        // (the question was asked again). Otherwise the stored question is a newer one that nobody has answered.
        var chosen = System.Text.RegularExpressions.Regex.Match(text, @"^Option [A-Z]:[ \t]*(?<text>[^\r\n]*)").Groups["text"].Value.Trim();
        var offered = chosen.Length > 0 && (stored.Options ?? []).Any(o => string.Equals(o.Trim(), chosen, StringComparison.OrdinalIgnoreCase));
        return answer.CreatedAt >= record.TriagedAt || offered
            ? [new TaskQuestion(stored.Reason.Trim(), record.TriagedAt, text, answer.CreatedAt)]
            : [];
    }

    /// <summary>
    /// The comments a person or the pool master wrote on a local task after its last implementer run, oldest first (ADR 0268).
    /// A tracker copy never gets here: its comments stay untrusted data.
    /// </summary>
    public static IReadOnlyList<string> PersonNotesOf(LocalTaskService tasks, string id)
    {
        if (!LocalTaskService.TryParseNumber(id, out var number) || tasks.Show(number) is not { } detail)
        {
            return [];
        }

        // Only a builder run that finished with a result uses comments up: a run that crashed, was stopped or hit a usage
        // limit never acted on them, so the next run gets them again. The cut-off is that run's start, because the comments
        // it got were written before it.
        var last = new Autopilot.Core.Runs.AgentRunStore(tasks.Workspace, tasks.ProjectKey).ForTask(id)
            .Where(r => (r.Role == Autopilot.Core.Runs.AgentRunRoles.Builder || r.Role == Autopilot.Core.Pipeline.AutopilotPipeline.FixStepId) && r.EndedAt is not null && r.Succeeded == true)
            .Select(r => (DateTimeOffset?)r.StartedAt).DefaultIfEmpty().Max();
        return PersonNotes.After(detail.Comments, last, LocalTaskService.DefaultAuthor());
    }

    /// <summary>Whether a person wrote any comment on the task, or on the local copy of a tracker item, sent to the tracker or not (ADR 0307).</summary>
    private static bool PersonCommentedOn(LocalTaskService tasks, bool localTask, string id)
    {
        var task = !localTask ? tasks.FindByExternalId(id) : LocalTaskService.TryParseNumber(id, out var number) ? tasks.Get(number) : null;
        return task is not null && tasks.Show(task.Number) is { } detail && PersonAnswers.HasPersonComment(detail.Comments);
    }

    /// <summary>
    /// The comments a person wrote in Autopilot on the copy of a tracker item, oldest first: not the ones Autopilot wrote itself
    /// and not the ones already sent to the tracker (triage reads those there).
    /// </summary>
    public static IReadOnlyList<string> LocalAnswersOf(LocalTaskService tasks, string id) =>
        tasks.FindByExternalId(id) is { } copy && tasks.Show(copy.Number) is { } detail
            ? [.. detail.Comments.Where(c => !c.Synced && !string.Equals(c.Author, "autopilot", StringComparison.OrdinalIgnoreCase)).Select(c => c.Body)]
            : [];

    /// <summary>
    /// The agent runner of a project: the one the context gives (tests), otherwise Claude Code headless. Either way the
    /// project skill is added to every run. This is the only place a runner is made, so no agent starts without it.
    /// </summary>
    public static IAgentRunner CreateRunner(CliContext context, AutopilotConfig config, string projectRoot, string? dataFolder, Autopilot.Core.Workspace.Workspace? workspace = null, ClaudeCodeRunnerOptions? options = null) =>
        new ProjectSkillRunner(context.RunnerFactory?.Invoke() ?? new ClaudeCodeRunner(options ?? RunnerOptions(context, config, workspace)), projectRoot, dataFolder);

    /// <summary>The bare agent runner (no project skill): the context's, otherwise Claude Code headless.</summary>
    public static IAgentRunner CreateBareRunner(CliContext context, AutopilotConfig config) =>
        context.RunnerFactory?.Invoke() ?? new ClaudeCodeRunner(RunnerOptions(context, config));

    /// <summary>
    /// The runner options: the implementer's resolved model and effort (flag, pool, project or default). The runner
    /// applies them to implementer runs only; the pipeline adds the task's labels per run in the request.
    /// </summary>
    public static ClaudeCodeRunnerOptions RunnerOptions(CliContext context, AutopilotConfig config, Autopilot.Core.Workspace.Workspace? workspace = null)
    {
        // Whatever the source (flag, pool, project or default), the resolved value is carried. A task label is per task, so it is not known here.
        var resolved = Autopilot.Core.Models.ModelResolver.Resolve(config, Autopilot.Core.Models.ModelRole.Implementer, cli: context.ModelSelection);
        return new ClaudeCodeRunnerOptions
        {
            HookCommand = HookCommandLine.Build(Environment.ProcessPath, System.Reflection.Assembly.GetEntryAssembly()?.Location),
            PostHookCommand = HookCommandLine.Build(Environment.ProcessPath, System.Reflection.Assembly.GetEntryAssembly()?.Location, hook: HookCommandLine.PostToolUse),
            // A full test run of an agent takes the same slots as the gates (ADR 0343).
            TestSlots = TestSlotsOf(workspace),
            MaxConcurrentTestSteps = config.Gate.MaxConcurrentTestSteps,
            PassEnvironment = config.PassEnvironment,
            Model = resolved.Model,
            Effort = resolved.Effort,
            // The policy guards the files of this workspace wherever it is (ADR 0280).
            WorkspaceRoot = workspace?.Root,
            SignIns = workspace is null ? null : new Autopilot.Core.Workspace.ClaudeSignInRotation(workspace),
            // The sessions of runs, so one that was killed hard is deleted later (ADR 0287).
            Sessions = workspace is null ? null : new ClaudeSessionRecords(Path.Combine(workspace.Root, ClaudeSessionRecords.FolderName)),
            Log = context.Error.WriteLine,
            // The version check starts claude with the environment of an agent run; only a successful answer is kept.
            // Its hook-failure warning (ADR 0299) goes to Log, which is the error output of the command, not the run log.
            ReadVersion = (executable, ct) => ClaudeVersionProbe.Shared.ReadAsync(executable, config.PassEnvironment, ct),
        };
    }

    /// <summary>
    /// Picks the work item source and the publisher from the config. The local bundle is always
    /// written; with Azure DevOps the draft pull request is opened after it.
    /// The module lives as long as the process (one command), so it is not disposed here.
    /// </summary>
    public static (IWorkItemSource WorkItems, IPublisher Publisher) CreateModules(string projectRoot, AutopilotConfig config, string? dataFolder = null, LocalTaskService? tasks = null, Autopilot.Core.Intake.GhProcessRun? gitHubRun = null, AzureDevOpsModuleOptions? adoOptions = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var workItems = CreateLocalModules(projectRoot, dataFolder, tasks).WorkItems;
        IPublisher publisher = new LocalPublisher(projectRoot, dataFolder);

        // The task history wraps the whole chain (local, then GitHub or Azure DevOps), so it sees the final result: a refusal of
        // the remote (ADR 0325) is shown as a refusal, not as a draft the local publisher wrote first.
        IPublisher WithHistory(IPublisher chain) => tasks is null ? chain : new TaskHistoryPublisher(chain, tasks);

        if (GitHubPublisher.IsSelected(config.Modules.Publisher))
        {
            // ADR 0197: the local bundle first, then the branch is pushed and a pull request is opened with gh.
            var github = new GitHubPublisher(projectRoot, config.Remote, config.BaseBranch, Autopilot.Core.Git.NamingTemplates.TaskBranchPrefix(config),
                config.Publisher.Draft, id => tasks is not null && LocalTaskService.TryParseNumber(id, out var number) ? tasks.Get(number)?.ExternalId : null, gitHubRun,
                new AutoMergeOptions(config.Publisher.AutoMerge, config.RiskPaths, config.Publisher.LeakPatterns,
                    id => tasks is not null && new AssertionApprovalStore(tasks.Workspace.ProjectFolder(tasks.ProjectKey)).Pending(id) is not null),
                tasks is null ? null : new Autopilot.Core.Pool.PushedHeadStore(tasks.Workspace, tasks.ProjectKey));
            publisher = new LocalThenRemotePublisher(publisher, github);
            if (tasks is not null)
            {
                // The decision is in the final result only, so it is stored here, outside the local task history publisher.
                publisher = new AutoMergeRecordingPublisher(publisher, tasks);
            }
        }

        var adoForItems = AzureDevOpsModule.IsSelected(config.Modules.WorkItems);
        var adoForPublisher = AzureDevOpsModule.IsSelected(config.Modules.Publisher);
        if (!adoForItems && !adoForPublisher)
        {
            return (workItems, WithHistory(publisher));
        }

        try
        {
            // Both modules read the same settings block; the publisher's wins when both are set.
            var module = adoForPublisher ? config.Modules.Publisher : config.Modules.WorkItems;
            // A project with a sync.writeBack setting keeps no fixed triage comment: the triaged write-back rule writes it, or nothing does (ADR 0137).
            var options = (adoOptions ?? new AzureDevOpsModuleOptions()) with { LegacyTriageComment = !config.Sync.WriteBack.IsConfigured };
            var ado = AzureDevOpsModule.Create(module, projectRoot, config.BaseBranch, Autopilot.Core.Git.NamingTemplates.TaskBranchPrefix(config), requireRepository: adoForPublisher, options, config.Remote, config.Publisher.Draft);
            if (adoForItems)
            {
                workItems = ado.WorkItems;
            }

            if (adoForPublisher)
            {
                publisher = new LocalThenRemotePublisher(publisher, ado.CreatePublisher());
            }
        }
        catch (AzureDevOpsSettingsException ex)
        {
            throw new ProjectSetupException(ex.Message);
        }

        return (workItems, WithHistory(publisher));
    }

    /// <summary>
    /// The tracker write-back of a pool run (<c>sync.writeBack</c>, ADR 0073). The settings are read again for every
    /// event. The connector is the project's Azure DevOps module (the publisher's block wins over the work items'
    /// block, as everywhere), built on the first write and kept for the run; it signs in as that block's <c>auth</c> says.
    /// </summary>
    public static Autopilot.Core.Sync.TrackerWriteBackService CreateWriteBack(
        string projectKey, ProjectTarget target, CliContext context, Func<AutopilotConfig> config, TimeProvider clock)
    {
        AzureDevOpsModule? module = null;
        var gate = new object();
        Autopilot.Core.Sync.ITrackerWriteBackConnector? Connector()
        {
            var current = config();
            var block = AzureDevOpsModule.IsSelected(current.Modules.Publisher) ? current.Modules.Publisher
                : AzureDevOpsModule.IsSelected(current.Modules.WorkItems) ? current.Modules.WorkItems
                : null;
            if (block is null)
            {
                return null;
            }

            lock (gate)
            {
                module ??= AzureDevOpsModule.Create(block, target.RepoRoot, current.BaseBranch, Autopilot.Core.Git.NamingTemplates.TaskBranchPrefix(current),
                    requireRepository: false, context.AzureDevOps, current.Remote, current.Publisher.Draft);
                return new AzureDevOpsWriteBackConnector(module.Writeback);
            }
        }

        // ADR 0110: the GitHub issue goes through gh, an Azure DevOps work item through the project's module; the settings read again
        // for every event, with closeOnMerge: true of an old config read as the default GitHub rule on released.
        var gitHub = new Autopilot.Core.Sync.GitHubWriteBackConnector(() => config().Intake.Github, context.IssueCloser ?? new Autopilot.Core.Intake.GhCliIssueCloser());
        // ADR 0261: the triage and final comments of a task of the HTTP task source go to its comments call.
        Autopilot.Core.Sync.ITrackerWriteBackConnector? TaskSource() =>
            HttpIntakeAutomationHost.IsComplete(config().Intake.Http)
                ? new Autopilot.Core.Intake.HttpTaskSourceWriteBackConnector(() => Autopilot.Core.Intake.HttpTaskSourceClient.Create(config().Intake.Http))
                : null;
        var routed = new Autopilot.Core.Sync.SourceRoutedWriteBackConnector(() => gitHub, Connector, TaskSource);
        // A tracker project's pool id is the tracker's number, the external id of the local copy; a local project's is the local number.
        var trackerCopies = target.Project is { } tracked && tracked.TaskSource != Autopilot.Core.Workspace.ProjectRegistry.LocalSource && target.Workspace is { } trackedWorkspace
            ? new LocalTaskService(trackedWorkspace, tracked.Key)
            : null;
        var history = target.LocalTasks ?? trackerCopies;
        return new Autopilot.Core.Sync.TrackerWriteBackService(projectKey, () => EffectiveWriteBack(config()),
            number => target.LocalTasks?.Get(number), () => routed,
            new Autopilot.Core.Sync.SyncOutbox(ProjectPaths.WriteBackOutboxFolder(target.RepoRoot, target.DataFolder)),
            clock,
            audit: (number, summary, detail) => history?.AppendHistory(number, LocalTaskService.HistoryKind.WriteBack, summary, detail),
            findTrackerTask: trackerCopies is null ? null : id => trackerCopies.FindByExternalId(id),
            log: target.Workspace is { } ws
                ? line => new Autopilot.Core.Pool.PoolStateStore(ws, projectKey).AppendPoolLog(
                    clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) + " " + line)
                : null);
    }

    /// <summary>The write-back settings in effect: <c>sync.writeBack</c> plus the legacy <c>intake.github.closeOnMerge</c> rule (ADR 0110, section 6).</summary>
    public static SyncWriteBackConfig EffectiveWriteBack(AutopilotConfig config) =>
        Autopilot.Core.Intake.HttpIntakeAutomation.EffectiveWriteBack(config);

    /// <summary>
    /// The local source and publisher. With <paramref name="tasks"/> (a registered project whose tasks are local) the
    /// work items are the workspace tasks and the gate verdict and draft are appended to their history; otherwise
    /// they are the repository-local task files.
    /// </summary>
    public static (IWorkItemSource WorkItems, IPublisher Publisher) CreateLocalModules(string projectRoot, string? dataFolder, LocalTaskService? tasks)
    {
        IPublisher publisher = new LocalPublisher(projectRoot, dataFolder);
        return tasks is null
            ? (new LocalWorkItemSource(projectRoot, dataFolder), publisher)
            : (new LocalTaskWorkItemSource(tasks, new TriageStore(projectRoot, dataFolder)), new TaskHistoryPublisher(publisher, tasks));
    }

    /// <summary>
    /// The diagnostics MCP server for agent runs when modules.diagnostics.type is "jsonl", else null.
    /// The path setting is checked here so a bad path stops the run before any agent starts.
    /// </summary>
    /// <summary>
    /// The gate's facts collector of a project. A registered project shares the test slots of its workspace folder with every
    /// pool of that workspace (ADR 0262); without a workspace the limit holds inside this process.
    /// </summary>
    internal static GateFactsCollector CreateFacts(GitClient git, AutopilotConfig config, string worktreeRoot, string projectRoot, string? dataFolder, Autopilot.Core.Workspace.Workspace? workspace) =>
        new(git, config, worktreeRoot)
        {
            BaseCacheFolder = ProjectPaths.GateBaseCacheFolder(projectRoot, dataFolder),
            SetupCacheFolder = ProjectPaths.SetupCacheFolder(projectRoot, dataFolder),
            TestSlots = TestSlotsOf(workspace),
        };

    private static GateTestSlots TestSlotsOf(Autopilot.Core.Workspace.Workspace? workspace) =>
        workspace is null ? GateTestSlots.Shared : GateTestSlots.For(Path.Combine(workspace.Root, GateTestSlots.FolderName));

    public static McpServerSpec? DiagnosticsServerFor(string projectRoot, AutopilotConfig config, string? dataFolder = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!DiagnosticsMcp.IsEnabled(config.Modules.Diagnostics))
        {
            return null;
        }

        try
        {
            DiagnosticsSourceFactory.Create(projectRoot, config.Modules.Diagnostics);
        }
        catch (DiagnosticsConfigException ex)
        {
            throw new ProjectSetupException(ex.Message);
        }

        return DiagnosticsServerCommand.Build(
            Environment.ProcessPath, System.Reflection.Assembly.GetEntryAssembly()?.Location, projectRoot, dataFolder: dataFolder);
    }
}

/// <summary>Writes the local bundle first (the audit trail), then publishes remotely.</summary>
public sealed class LocalThenRemotePublisher(IPublisher local, IPublisher remote) : IPublisher
{
    public async Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct)
    {
        var localResult = await local.PublishAsync(request, ct).ConfigureAwait(false);
        if (!localResult.Succeeded)
        {
            return localResult;
        }

        var remoteResult = await remote.PublishAsync(request, ct).ConfigureAwait(false);
        return remoteResult.Succeeded
            ? remoteResult
            : remoteResult with { Error = $"{remoteResult.Error} (the local bundle is in {localResult.Location})" };
    }
}

/// <summary>The project is not set up well enough to run; the message says what to do.</summary>
public sealed class ProjectSetupException(string message) : Exception(message);
