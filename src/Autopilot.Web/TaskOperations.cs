using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Jobs;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>Tasks: lists, local task changes, starting a run. Every method is one call into the core.</summary>
public sealed partial class TaskOperations(WebUiOptions options)
{
    public const string AnswerHeading = "## Answer from a person";

    public async Task<TaskListView> ListAsync(ProjectScope scope, CancellationToken ct, TaskQuery? query = null)
    {
        query ??= new TaskQuery();
        if (query.State is { Length: > 0 } state && !TaskQuery.States.Contains(state))
        {
            throw new ArgumentException($"The state must be one of: {string.Join(", ", TaskQuery.States)}.");
        }

        if (query.State == TaskQuery.ClosedState)
        {
            return await ClosedListAsync(scope, query, ct).ConfigureAwait(false);
        }

        // The release selection narrows the list before anything is counted, so the counters follow it.
        var all = (await scope.CreatePageList().ListAsync(ct).ConfigureAwait(false)).Where(e => ReleaseCatalog.Matches(query.Release, e.Release)).ToList();
        var jobs = scope.Jobs.List();
        var active = jobs.Where(j => j.IsActive && j.Kind == JobKinds.Implement).GroupBy(j => j.WorkItemId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.Ordinal);
        var triageJobs = jobs.Where(j => j.Kind == JobKinds.Triage).GroupBy(j => j.WorkItemId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var counts = new TaskCounts(
            all.Count,
            all.Count(i => i.Triage is { Label: "needs-human" }),
            all.Count(i => i.Triage is { Label: "agent-ready" }),
            all.Count(i => i.Triage is null),
            all.Count(i => i.Triage is { Stale: true }));

        var matching = all.Where(query.Matches).ToList();
        var pageSize = query.PageSize is { } size ? Math.Clamp(size, 1, TaskQuery.MaxPageSize) : Math.Max(matching.Count, 1);
        var pages = Math.Max(1, (matching.Count + pageSize - 1) / pageSize);
        var page = Math.Clamp(query.Page, 1, pages);
        var items = matching.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        return ViewOf(scope, items, matching.Count, page, pageSize, active, counts, triageJobs);
    }

    /// <summary>
    /// The closed tasks, most recently closed first, for the Pipeline page's State "closed". The open list never holds
    /// them (a work item source lists open work only), so they come from the workspace copies of the tasks: the local tasks of a
    /// local project, the imported copies of a tracker project (their id is the tracker id, as everywhere else). One read
    /// returns at most <see cref="TaskQuery.ClosedPageSize"/> of them unless a page size is given, and the triage and the card
    /// are read for those only. The page asks for them only when the person picks the state, so the default read stays as small
    /// as before. The release selection does not narrow them: a copy keeps no iteration to match.
    /// </summary>
    private async Task<TaskListView> ClosedListAsync(ProjectScope scope, TaskQuery query, CancellationToken ct)
    {
        var tracker = scope.Project.TaskSource != ProjectRegistry.LocalSource;
        var service = scope.LocalTasks ?? new LocalTaskService(scope.Workspace, scope.Project.Key);
        var search = query.Search?.Trim();
        var matching = service.List(includeClosed: true)
            .Where(t => t.Closed)
            .Where(t => string.IsNullOrEmpty(search)
                || t.Title.Contains(search, StringComparison.OrdinalIgnoreCase)
                || (tracker ? t.ExternalId ?? t.Id : t.Id).Equals(search.TrimStart('#'), StringComparison.Ordinal))
            .OrderByDescending(t => t.ClosedAt ?? t.UpdatedAt)
            .ThenByDescending(t => t.Number)
            .ToList();
        var pageSize = Math.Clamp(query.PageSize ?? TaskQuery.ClosedPageSize, 1, TaskQuery.MaxPageSize);
        var pages = Math.Max(1, (matching.Count + pageSize - 1) / pageSize);
        var page = Math.Clamp(query.Page, 1, pages);
        var shown = matching.Skip((page - 1) * pageSize).Take(pageSize)
            .Select(t => LocalTaskWorkItemSource.ToItem(t) with { Id = tracker ? t.ExternalId ?? t.Id : t.Id }).ToList();
        var items = await scope.CreateList().ListAsync(shown, ct).ConfigureAwait(false);
        var triageJobs = scope.Jobs.List().Where(j => j.Kind == JobKinds.Triage).GroupBy(j => j.WorkItemId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var counts = new TaskCounts(matching.Count, 0, 0, 0, 0);
        return ViewOf(scope, items, matching.Count, page, pageSize, new Dictionary<string, string>(StringComparer.Ordinal), counts, triageJobs);
    }

    private static TaskListView ViewOf(ProjectScope scope, IReadOnlyList<WorkItemListEntry> items, int total, int page, int pageSize,
        IReadOnlyDictionary<string, string> active, TaskCounts counts, IReadOnlyDictionary<string, JobRecord> triageJobs)
    {
        // A task the pool worked on is merged by the final PR, not by a person per task (D-051).
        var byPool = new PoolRunEventStore(scope.Workspace, scope.Project.Key).TaskIds().ToHashSet(StringComparer.Ordinal);
        var costs = scope.AgentRuns.CostByTask();
        var facts = PipelineFacts.Read(scope);
        var eventCounts = scope.Runs.List().GroupBy(r => r.WorkItemId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var budgets = BudgetTexts(scope);
        var history = HistoryOf(scope);
        var config = scope.Settings.Read().Config;
        var shape = PipelineShape.Of(config);
        var slots = RunningSlots(scope);
        var runs = RunViews(scope, items.Select(i => i.Id));
        // A draft a person merged on the tracker reads as merged, from the cached answer: the list never waits for the tracker.
        items = [.. items.Select(i => DraftMerges.Notice(scope, i, config))];
        return new TaskListView(items, scope.LocalTasks is not null, scope.LegacyTaskFiles, active, Status(scope), total, page, pageSize, counts, triageJobs,
            items.ToDictionary(i => i.Id, i => Following(history, slots, i.Id, active.ContainsKey(i.Id), shape, runs.GetValueOrDefault(i.Id), PipelineSteps.CardOf(i, active.ContainsKey(i.Id), eventCounts.GetValueOrDefault(i.Id), i.LastRun is not null && HasSystemDiff(scope, i.Id), byPool.Contains(i.Id), costs.TryGetValue(i.Id, out var cost) ? cost : null, facts.ParkReasonOf(i.Id), facts.MergedIntoOf(i), budgets.GetValueOrDefault(i.Id), history.ShapeOf(shape, i.Id), history.HasHistory(i.Id), history.SpecApplies(config.Spec, i), facts.ReleasedOf(i), facts.IsGroup(i.Id), runs.GetValueOrDefault(i.Id))), StringComparer.Ordinal),
            PoolRunning(scope), scope.Options.ListCache.NoticeFor(scope.Project.Key), config.Publisher.Draft);
    }

    /// <summary>The tasks the pool runs now (its running slots), for "Running only" on the Pipeline page (D-044).</summary>
    /// Running slots left behind by a pool that died do not count.
    public static IReadOnlyDictionary<string, PoolRunningView> PoolRunning(ProjectScope scope)
    {
        var state = new PoolStateStore(scope.Workspace, scope.Project.Key);
        if (!PoolAlive(scope, state))
        {
            return new Dictionary<string, PoolRunningView>(StringComparer.Ordinal);
        }

        return state.Slots()
            .Where(s => s.State == "running")
            .GroupBy(s => s.WorkItemId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => { var s = g.First(); return new PoolRunningView(s.Stage, s.Attempt, s.StageSince ?? s.Since, s.Detail); }, StringComparer.Ordinal);
    }

    /// <summary>True while the pool run that owns the project's slots is alive, by the rule of <see cref="PoolStateStore.ReleaseDead"/>.</summary>
    public static bool PoolAlive(ProjectScope scope, PoolStateStore state) =>
        state.IsRunAlive(scope.Options.Clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, scope.Options.IsProcessAlive ?? ProjectRunLock.IsAlive, Environment.ProcessId);

    /// <summary>
    /// One task with its Pipeline card, for the shared detail panel when the task is not in the page of the list the
    /// page loaded (D-036). The same data the list gives for it.
    /// </summary>
    public Task<TaskCardView> CardAsync(ProjectScope scope, string id, CancellationToken ct) => CardAsync(scope, scope.CreateList(), id, ct);

    private static async Task<TaskCardView> CardAsync(ProjectScope scope, WorkItemListService list, string id, CancellationToken ct)
    {
        var all = await list.ListAsync(ct).ConfigureAwait(false);
        var item = all.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.Ordinal)) ?? throw new NotFoundException($"There is no task {id}.");
        return CardOf(scope, item);
    }

    /// <summary>
    /// The card of a task that may be closed: the open list first, then the closed copies of the workspace. Null when there is none.
    /// Never waits for the tracker: the cached list or the kept copies answer, and a list that is missing is read in the background.
    /// </summary>
    public async Task<PipelineCard?> FindCardAsync(ProjectScope scope, string id, CancellationToken ct)
    {
        try
        {
            return (await CardAsync(scope, scope.CreateCachedList(), id, ct).ConfigureAwait(false)).Card;
        }
        catch (NotFoundException)
        {
            var tracker = scope.Project.TaskSource != ProjectRegistry.LocalSource;
            var service = scope.LocalTasks ?? new LocalTaskService(scope.Workspace, scope.Project.Key);
            var task = service.List(includeClosed: true).FirstOrDefault(t => t.Closed && string.Equals(tracker ? t.ExternalId ?? t.Id : t.Id, id, StringComparison.Ordinal));
            if (task is null) return null;
            var entries = await scope.CreateList().ListAsync([LocalTaskWorkItemSource.ToItem(task) with { Id = id }], ct).ConfigureAwait(false);
            return CardOf(scope, entries[0]).Card;
        }
    }

    private static TaskCardView CardOf(ProjectScope scope, WorkItemListEntry item)
    {
        item = DraftMerges.Notice(scope, item);
        var id = item.Id;
        var active = scope.Jobs.List().Any(j => j.IsActive && j.Kind == JobKinds.Implement && string.Equals(j.WorkItemId, id, StringComparison.Ordinal));
        var events = scope.Runs.List().Count(r => string.Equals(r.WorkItemId, id, StringComparison.Ordinal));
        var history = HistoryOf(scope);
        var config = scope.Settings.Read().Config;
        var facts = PipelineFacts.Read(scope);
        var shape = PipelineShape.Of(config);
        var run = RunViews(scope, [id]).GetValueOrDefault(id);
        return WithAutoMerge(scope, id, new TaskCardView(item, Following(history, RunningSlots(scope), id, active, shape, run, PipelineSteps.CardOf(item, active, events, item.LastRun is not null && HasSystemDiff(scope, id), new PoolRunEventStore(scope.Workspace, scope.Project.Key).TaskIds().Contains(id, StringComparer.Ordinal),
            scope.AgentRuns.CostByTask().TryGetValue(id, out var cost) ? cost : null, facts.ParkReasonOf(id), facts.MergedIntoOf(item), BudgetTexts(scope).GetValueOrDefault(id),
            history.ShapeOf(shape, id), history.HasHistory(id), history.SpecApplies(config.Spec, item), facts.ReleasedOf(item), facts.IsGroup(id), run))));
    }

    /// <summary>ADR 0235: the auto-merge decision stored when the pull request was published, with its reason.</summary>
    private static TaskCardView WithAutoMerge(ProjectScope scope, string id, TaskCardView card) =>
        card with
        {
            AutoMerge = new Autopilot.Core.PullRequests.AutoMergeStore(scope.Workspace.ProjectFolder(scope.Project.Key)).Get(id),
            Ratings = new Autopilot.Core.PullRequests.ChangeRatingStore(scope.Workspace.ProjectFolder(scope.Project.Key)).Get(id),
            SecondOpinionNotRun = SecondOpinionNotRunOf(Autopilot.Core.Local.ProjectPaths.RunFolder(scope.Project.RepositoryFolder, id, scope.DataFolder)),
        };

    /// <summary>ADR 0247: the not-run second opinion stored in the run folder, or null when the file is missing or holds a real opinion.</summary>
    internal static Autopilot.Core.SecondOpinionNotRun? SecondOpinionNotRunOf(string runFolder)
    {
        try
        {
            var path = Path.Combine(runFolder, Autopilot.Core.Pipeline.AutopilotPipeline.SecondOpinionFileName);
            if (!File.Exists(path))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("notRun", out var flag) || flag.ValueKind != JsonValueKind.True)
            {
                return null;
            }

            var model = root.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? string.Empty : string.Empty;
            var reason = root.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() ?? string.Empty : string.Empty;
            return new Autopilot.Core.SecondOpinionNotRun(model, reason);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>What the stored steps say about each task: which tasks have any, and which ran Spec. Read once per list.</summary>
    // Running slots left behind by a pool that died do not count as running (ADR 0202).
    private static Dictionary<string, Autopilot.Core.Pool.PoolSlot> RunningSlots(ProjectScope scope)
    {
        var state = new Autopilot.Core.Pool.PoolStateStore(scope.Workspace, scope.Project.Key);
        return !PoolAlive(scope, state) ? new Dictionary<string, Autopilot.Core.Pool.PoolSlot>(StringComparer.Ordinal)
            : state.Slots()
                .Where(s => s.State == "running" && s.WorkItemId is not null)
                .GroupBy(s => s.WorkItemId!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
    }

    /// <summary>
    /// The current run (the newest <c>pipeline_runs</c> row) of each of the tasks that has one (ADR 0202). A run is live while the pool beat
    /// is alive and the task has a running or waiting slot; a run that has not ended and is not live shows as stopped. Tasks with no run are left out:
    /// the pages derive their state as they did before the run model.
    /// </summary>
    public static IReadOnlyDictionary<string, TaskRunView> RunViews(ProjectScope scope, IEnumerable<string> ids)
    {
        var wanted = ids.ToHashSet(StringComparer.Ordinal);
        var current = scope.PipelineRuns.CurrentByTask();
        // Live: a live pool beat and a slot of the task that has not ended ("running", or "waiting" for a usage limit, the gate or the merge).
        // An "interrupted" slot, or any slot of a dead pool, is not live.
        var state = new PoolStateStore(scope.Workspace, scope.Project.Key);
        var running = !PoolAlive(scope, state) ? new HashSet<string>(StringComparer.Ordinal)
            : state.Slots().Where(s => s.State is "running" or "waiting").Select(s => s.WorkItemId).ToHashSet(StringComparer.Ordinal);
        var views = new Dictionary<string, TaskRunView>(StringComparer.Ordinal);
        foreach (var (task, run) in current.Where(c => wanted.Contains(c.Key)))
        {
            views[task] = TaskRunView.Of(scope.PipelineRuns, run, running.Contains(task))!;
        }

        return views;
    }

    // A task a pool slot or a job runs now draws the dots its panel draws; any other card stays as it is.
    private static PipelineCard Following(TaskHistory history, Dictionary<string, Autopilot.Core.Pool.PoolSlot> slots, string id, bool jobActive, PipelineShape shape, TaskRunView? run, PipelineCard card)
    {
        var slot = slots.GetValueOrDefault(id);
        if (slot is null && !jobActive) return card;
        var live = PipelineLiveSteps.StagesOf(OfCurrentRun(history.Runs[id], run), slot, shape: history.ShapeOf(shape, id), byPool: card.ByPool);
        return card with { Dots = PipelineSteps.FollowRun(card.Dots, live), Detail = PipelineSteps.WhileRunning(card.Detail, slot) };
    }

    /// <summary>
    /// The agent steps that belong to the task's current run (ADR 0202), so a step of an earlier attempt is never shown as current: those
    /// started before the run was made. Only while the run is at a step of the pool; a run that has ended, and a task with no run row, keep all steps.
    /// </summary>
    public static IReadOnlyList<Autopilot.Core.Runs.AgentRunRecord> OfCurrentRun(IEnumerable<Autopilot.Core.Runs.AgentRunRecord> agentRuns, TaskRunView? run) =>
        run is not { InFlight: true } ? [.. agentRuns]
            : [.. agentRuns.Where(r => r.StartedAt >= run.Run.CreatedAt && (run.Run.PoolRunId is null || r.PipelineRunId is null || r.PipelineRunId == run.Run.PoolRunId))];

    private sealed record TaskHistory(HashSet<string> Tasks, HashSet<string> SpecRan, HashSet<string> SpecAny, ILookup<string, string> Roles, ILookup<string, Autopilot.Core.Runs.AgentRunRecord> Runs)
    {
        public bool HasHistory(string id) => Tasks.Contains(id);

        public bool Has(string id, string role) => Roles[id].Contains(role);

        public PipelineShape ShapeOf(PipelineShape shape, string id) => shape.ForTask(Roles[id]);

        /// <summary>Spec shows for a task it ran for, or, before the task is built or closed, for a UI task (by the task's title, labels and the project's spec settings).</summary>
        public bool SpecApplies(Autopilot.Core.Config.SpecConfig spec, WorkItemListEntry item) =>
            SpecRan.Contains(item.Id) || (!SpecAny.Contains(item.Id) && !Has(item.Id, Autopilot.Core.Runs.AgentRunRoles.Builder) && !Autopilot.Core.Tasks.TrackerDoneStates.IsDone(item.State) && Autopilot.Core.Spec.UiTaskDetector.IsUiTask(spec, item.Title, null, item.Labels));
    }

    private static TaskHistory HistoryOf(ProjectScope scope)
    {
        var runs = scope.AgentRuns.All();
        return new TaskHistory(
            runs.Select(r => r.TaskId).ToHashSet(StringComparer.Ordinal),
            runs.Where(r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Spec && !r.Skipped).Select(r => r.TaskId).ToHashSet(StringComparer.Ordinal),
            runs.Where(r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Spec).Select(r => r.TaskId).ToHashSet(StringComparer.Ordinal),
            runs.Select(r => (r.TaskId, r.Role)).Distinct().ToLookup(x => x.TaskId, x => x.Role, StringComparer.Ordinal),
            runs.ToLookup(r => r.TaskId, StringComparer.Ordinal));
    }

    /// <summary>How much of its budget each task with a counted run used, as the card's meta line says it.</summary>
    private static IReadOnlyDictionary<string, string> BudgetTexts(ProjectScope scope)
    {
        var config = scope.Settings.Read().Config.Pool.Budget;
        if (config.TaskRuns is null && config.TaskHours is null)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        return TaskBudget.All(new PoolStateStore(scope.Workspace, scope.Project.Key), config, scope.Options.Clock.GetUtcNow())
            .ToDictionary(p => p.Key, p => p.Value.UsedUp ? p.Value.Text + " (used up)" : p.Value.Text, StringComparer.Ordinal);
    }

    /// <summary>True when a system diff page is stored for the work item's runs (the same file the endpoint serves).</summary>
    private static bool HasSystemDiff(ProjectScope scope, string workItemId)
    {
        try
        {
            return File.Exists(Autopilot.Core.Diff.SystemDiffGenerator.PagePath(
                Autopilot.Core.Local.ProjectPaths.RunFolder(scope.Project.RepositoryFolder, workItemId, scope.DataFolder)));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static RunStatus Status(ProjectScope scope) =>
        scope.Lock.Holder(scope.Project.Key) is { } held ? new RunStatus(true, held.Pid, held.Owner) : new RunStatus(false, null, null);

    public async Task<TaskDetailView> DetailAsync(ProjectScope scope, int number, CancellationToken ct)
    {
        // A tracker project's tasks are the ones imported into the workspace; they are read here, not changed.
        var tracker = scope.Project.TaskSource != ProjectRegistry.LocalSource;
        var source = tracker ? new LocalTaskService(scope.Workspace, scope.Project.Key) : Local(scope);
        var detail = tracker ? source.Show(ImportedNumber(source, number)) : source.Show(number);
        if (detail is null)
        {
            throw new NotFoundException(tracker
                ? $"Work item {number} is not imported yet. The tasks of this project live in its tracker."
                : $"There is no task {number}.", tracker ? await TrackerUrlAsync(scope, number, ct).ConfigureAwait(false) : null);
        }

        // Triage, jobs, the pool and runs of a tracker project know the item by its tracker id, not by the copy's number.
        var workItemId = tracker ? detail.Task.ExternalId ?? detail.Task.Id : detail.Task.Id;
        var triage = await WorkItemListService.SummarizeAsync(scope.Triage, LocalTaskWorkItemSource.ToItem(detail.Task) with { Id = workItemId }, ct).ConfigureAwait(false);
        var job = scope.Jobs.List().FirstOrDefault(j => j.Kind == JobKinds.Triage && j.WorkItemId == workItemId);
        // Only a tracker project has a last sync time; a local project has no tracker to read from.
        var lastSynced = tracker ? source.LastSyncedAt() : null;
        // The Spec tab: the kind of task and the parts of its Spec section, read with the project's own UI rule.
        var spec = Autopilot.Core.Spec.SpecSummary.Of(SpecRule(scope), LocalTaskWorkItemSource.ToItem(detail.Task));
        var item = LocalTaskWorkItemSource.ToItem(detail.Task) with { Id = workItemId };
        var investigation = Autopilot.Core.Investigate.InvestigationStore.ViewOf(InvestigateEnabled(scope), triage?.Kind == "investigate",
            await Autopilot.Core.Investigate.InvestigationStore.LoadAsync(scope.Project.RepositoryFolder, workItemId, scope.DataFolder, ct).ConfigureAwait(false), item);
        var stored = AtResultReader.ReadNewest(scope.Project.RepositoryFolder, workItemId, scope.DataFolder);
        return new TaskDetailView(detail.Task, detail.Comments, detail.History, triage, job, lastSynced, spec)
        {
            WorkItemId = workItemId,
            ReadOnly = tracker,
            Investigation = investigation,
            AcceptanceResults = [.. (stored?.Results ?? []).Select(r => new AcceptanceResultView(r.AcceptanceTest, Autopilot.Core.AtResult.StatusText(r.Status), r.Detail))],
            AcceptanceRun = stored is null ? null : new AcceptanceRunView(stored.At, stored.Published, stored.NotPublished),
        };
    }

    // The page of a work item that is not imported, from the list the Tasks page shows; a failed read gives no link.
    private static async Task<string?> TrackerUrlAsync(ProjectScope scope, int id, CancellationToken ct)
    {
        try
        {
            var entries = await scope.CreateList().ListAsync(ct).ConfigureAwait(false);
            return entries.FirstOrDefault(e => e.Id == id.ToString(System.Globalization.CultureInfo.InvariantCulture))?.Url;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// The number of the imported copy a tracker project's page asks for. The page knows a work item by its tracker
    /// id, so that is looked up first; a number that is no tracker id is taken as the copy's own number.
    /// </summary>
    internal static int ImportedNumber(LocalTaskService tasks, int idOrNumber) =>
        tasks.FindByExternalId(idOrNumber.ToString(System.Globalization.CultureInfo.InvariantCulture))?.Number ?? idOrNumber;

    // A project without a readable settings file uses the built-in rule.
    private static bool InvestigateEnabled(ProjectScope scope)
    {
        try
        {
            return scope.Settings.Read().Config.Investigate?.Enabled ?? true;
        }
        catch (Exception ex) when (ex is Autopilot.Core.Config.ConfigException or IOException)
        {
            return true;
        }
    }

    private static Autopilot.Core.Config.SpecConfig SpecRule(ProjectScope scope)
    {
        try
        {
            return scope.Settings.Read().Config.Spec ?? new Autopilot.Core.Config.SpecConfig();
        }
        catch (Exception ex) when (ex is Autopilot.Core.Config.ConfigException or IOException)
        {
            return new Autopilot.Core.Config.SpecConfig();
        }
    }

    /// <summary>The selection a count uses (see <see cref="ReleaseCatalog.Resolve"/>); null means every task.</summary>
    public string? ResolveRelease(ProjectScope scope, string? selection) => ReleasesOf(scope).Resolve(selection);

    /// <summary>How many of the tasks the pool runs now belong to the selected release (null: all of them).</summary>
    public async Task<int> PoolRunningInReleaseAsync(ProjectScope scope, string? release, CancellationToken ct, bool withoutWaiting = false)
    {
        var running = PoolRunning(scope);
        if (release is null || running.Count == 0)
        {
            return running.Count;
        }

        var entries = (await (withoutWaiting ? scope.CreateCachedList() : scope.CreateList()).ListAsync(ct).ConfigureAwait(false)).ToDictionary(e => e.Id, StringComparer.Ordinal);
        return running.Keys.Count(id => entries.TryGetValue(id, out var e) && ReleaseCatalog.Matches(release, e.Release));
    }

    /// <summary>Replaces the releases of the project. The same checks as the settings file run; nothing is written when one fails.</summary>
    public async Task<ReleasesView> SaveReleasesAsync(ProjectScope scope, ReleasesBody body, CancellationToken ct)
    {
        var items = new System.Text.Json.Nodes.JsonArray();
        foreach (var r in body.Items ?? [])
        {
            var item = new System.Text.Json.Nodes.JsonObject { ["name"] = r.Name?.Trim() ?? string.Empty, ["branch"] = r.Branch?.Trim() ?? string.Empty, ["state"] = string.IsNullOrWhiteSpace(r.State) ? ReleaseStates.Upcoming : r.State };
            if (!string.IsNullOrWhiteSpace(r.Iteration)) item["iteration"] = r.Iteration.Trim();
            if (!string.IsNullOrWhiteSpace(r.Start)) item["start"] = r.Start.Trim();
            if (!string.IsNullOrWhiteSpace(r.End)) item["end"] = r.End.Trim();
            items.Add(item);
        }

        var releases = new System.Text.Json.Nodes.JsonObject { ["items"] = items, ["defaultForNewTasks"] = string.IsNullOrWhiteSpace(body.DefaultForNewTasks) ? null : body.DefaultForNewTasks.Trim(), ["branchPattern"] = string.IsNullOrWhiteSpace(body.BranchPattern) ? null : body.BranchPattern.Trim() };
        scope.Settings.Save(new System.Text.Json.Nodes.JsonObject { ["releases"] = releases });
        return await ReleasesAsync(scope, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The create of the UI. With the HTTP task source (ADR 0261) the task is created in the source and only its address comes back
    /// (<c>createdInSource</c>); a source without that call refuses with its address. Otherwise it is <see cref="Add"/>.
    /// </summary>
    public async Task<object> AddAsync(ProjectScope scope, string title, string? body, IEnumerable<string>? labels, CancellationToken ct)
    {
        if (Autopilot.Core.Intake.SourceTaskCreator.ActiveFor(Local(scope)) is not { } http)
        {
            return Add(scope, title, body, labels);
        }

        var made = await Autopilot.Core.Intake.SourceTaskCreator.CreateAsync(http,
            Autopilot.Core.Intake.SourceTaskCreator.NewTask(title, body, null, "Created in the Autopilot UI."), ct).ConfigureAwait(false);
        return new { createdInSource = true, sourceId = made.Id, url = made.Url, source = http.Url!.Trim(), message = Autopilot.Core.Intake.SourceTaskCreator.Describe(http, made)
            + (labels?.Any() == true ? " Labels were not sent: the source has no field for them." : string.Empty) };
    }

    public LocalTask Add(ProjectScope scope, string title, string? body, IEnumerable<string>? labels) =>
        Local(scope).Add(title, body, ReleasesOf(scope).WithDefault(labels), Author());

    private static ReleaseCatalog ReleasesOf(ProjectScope scope) =>
        ReleaseCatalog.For(ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder).Releases, scope.Project.RepositoryFolder, scope.Options.RemoteBranches);

    /// <summary>The releases the selector offers, with how many open tasks each holds, and the tasks that have none.</summary>
    public async Task<ReleasesView> ReleasesAsync(ProjectScope scope, CancellationToken ct)
    {
        var catalog = ReleasesOf(scope);
        // The page draws after this call, so it never waits for the tracker: the cached list or the kept copies count.
        var entries = await scope.CreateCachedList().ListAsync(ct).ConfigureAwait(false);
        var counts = entries.GroupBy(e => e.Release ?? string.Empty, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        return new ReleasesView(
            [.. catalog.Items.Select(r => new ReleaseView(r.Name, r.Branch, r.Iteration, r.Start?.ToString("yyyy-MM-dd"), r.End?.ToString("yyyy-MM-dd"), r.State, counts.GetValueOrDefault(r.Name), catalog.IsDiscovered(r)))],
            catalog.Current?.Name,
            catalog.DefaultForNewTasks?.Name,
            counts.GetValueOrDefault(string.Empty),
            ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder).Releases.BranchPattern);
    }

    /// <summary>The image store of a project whose tasks are edited here; a tracker project is refused like any change.</summary>
    public TaskAttachments EditableAttachments(ProjectScope scope) => Local(scope).Attachments;

    public void Update(ProjectScope scope, int number, string? title, string? body, IEnumerable<string>? labels)
    {
        var tasks = Local(scope);
        tasks.Update(number, title, body, Author());
        if (labels is not null)
        {
            var current = (tasks.Get(number) ?? throw new NotFoundException($"There is no task {number}.")).Labels;
            var wanted = labels.SelectMany(l => l.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
            tasks.ChangeLabels(number, wanted, current.Where(c => !wanted.Contains(c, StringComparer.OrdinalIgnoreCase)));
        }
    }

    /// <summary>
    /// Saves title, text, labels, paths, parent and state in one request. Parent 0 clears the parent; null leaves it.
    /// A version that differs from the stored one throws <see cref="TaskVersionConflictException"/>.
    /// </summary>
    public void Save(ProjectScope scope, int number, TaskBody b)
    {
        var tasks = Local(scope);
        _ = tasks.Get(number) ?? throw new NotFoundException($"There is no task {number}.");
        tasks.Save(number, new TaskSave(
            b.Title, b.Body, b.Labels, b.Paths, b.Parent is not null, b.Parent is > 0 ? b.Parent : null, b.State, b.Version), Author());
    }

    public TaskComment Comment(ProjectScope scope, int number, string text) => Local(scope).Comment(number, text, Author());

    public bool SetClosed(ProjectScope scope, int number, bool closed)
    {
        if (!closed)
        {
            return Local(scope).Reopen(number, Author());
        }

        // A closed task leaves the pool too, so its Inbox card does not come back (D-069).
        var changed = Local(scope).Close(number, Author());
        scope.Pool.Remove(number.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return changed;
    }

    /// <summary>
    /// A person checked a merged task on dev or in production. Adds <c>verified:dev</c>, or <c>verified:prod</c>
    /// with <c>verified:dev</c>, the labels a person adds by hand, and returns the task's labels. A task that is not merged
    /// (its Merge step is not done) is refused, and so is a tracker project: its labels live in the tracker.
    /// </summary>
    public async Task<IReadOnlyList<string>> VerifyAsync(ProjectScope scope, string id, string? stage, CancellationToken ct)
    {
        string[] labels = stage?.Trim().ToLowerInvariant() switch
        {
            "dev" => [PipelineSteps.VerifiedDev],
            "prod" => [PipelineSteps.VerifiedDev, PipelineSteps.VerifiedProd],
            _ => throw new ArgumentException("stage is \"dev\" or \"prod\"."),
        };
        var tasks = Local(scope);
        if (!LocalTaskService.TryParseNumber(id, out var number) || tasks.Get(number) is not { } task)
        {
            throw new NotFoundException($"There is no task {id}.");
        }

        // A closed task counts as merged, as a closed tracker state does on the card; the task list leaves closed tasks out.
        var merged = task.Closed
            || (await CardAsync(scope, id, ct).ConfigureAwait(false)).Card.Dots.FirstOrDefault(d => d.Step == "Merge")?.State == DotState.Done;
        if (!merged)
        {
            throw new ConflictException($"Task {id} is not merged yet; it can be verified on {stage!.Trim().ToLowerInvariant()} once it is merged.");
        }

        return tasks.ChangeLabels(number, labels, null);
    }

    /// <summary>
    /// "Check again": runs the project's check of an environment for a task now (ADR 0170). A pass removes <c>verify-failed:&lt;env&gt;</c>
    /// and sets <c>verified:&lt;env&gt;</c>; a failure stays failed with a new history line. Refused without a check command.
    /// </summary>
    public async Task<object> CheckAgainAsync(ProjectScope scope, string id, string? stage, CancellationToken ct)
    {
        var environment = stage?.Trim().ToLowerInvariant();
        if (environment is not ("dev" or "prod"))
        {
            throw new ArgumentException("stage is \"dev\" or \"prod\".");
        }

        var tasks = Local(scope);
        if (!LocalTaskService.TryParseNumber(id, out var number) || tasks.Get(number) is null)
        {
            throw new NotFoundException($"There is no task {id}.");
        }

        var verify = scope.Settings.Read().Config.Verify;
        if (verify.CheckFor(environment) is null)
        {
            throw new ConflictException($"This project has no verify.checkCommand for {environment}.");
        }

        var runner = new VerifyCheckRunner(tasks, verify, scope.Project.RepositoryFolder, n =>
            Autopilot.Core.Pool.IntegrationService.StoredMerges(scope.Workspace, scope.Project.Key).LastOrDefault(m => m.WorkItemId == n.ToString(System.Globalization.CultureInfo.InvariantCulture))?.Commit);
        var outcome = await runner.RunAsync(number, environment, ct).ConfigureAwait(false);
        return new { passed = outcome.Passed, line = outcome.Line, labels = tasks.Get(number)!.Labels };
    }

    /// <summary>Puts the end of the output of a failed check on the red Verify chip of its environment (local tasks only).</summary>
    public IReadOnlyList<PipelineStage> WithVerifyFailures(ProjectScope scope, string id, IReadOnlyList<PipelineStage> stages)
    {
        if (scope.LocalTasks is not { } tasks || !LocalTaskService.TryParseNumber(id, out var number))
        {
            return stages;
        }

        var failures = new Dictionary<string, string>();
        foreach (var environment in new[] { "dev", "prod" })
        {
            if (stages.Any(s => s.Id == Autopilot.Core.Pipeline.PipelineDisplaySteps.Verify && s.SubSteps.Any(c => c.State == DotState.Problem && string.Equals(c.Name, environment, StringComparison.OrdinalIgnoreCase)))
                && VerifyCheckRunner.FailureText(tasks, number, environment) is { } text)
            {
                failures[environment] = text;
            }
        }

        return failures.Count == 0 ? stages : PipelineLiveSteps.WithVerifyFailures(stages, failures);
    }

    /// <summary>Moves a task or group under another task, or to the root (null). Cycles and unknown ids are rejected.</summary>
    public LocalTask SetParent(ProjectScope scope, int number, int? parentId)
    {
        var tasks = Local(scope);
        var previous = tasks.Get(number)?.ParentNumber;
        var moved = tasks.SetParent(number, parentId);
        if (previous != parentId)
        {
            TaskGrouping.DropUnusedGroup(tasks, previous);
        }

        return moved;
    }
}
