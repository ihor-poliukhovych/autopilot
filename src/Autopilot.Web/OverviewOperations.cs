using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Pool;
using Autopilot.Core.PullRequests;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>
/// The home page in one read: one card per registered project. Everything comes from the workspace database and the
/// kept copies, so no project waits for its tracker and none is asked; one project that cannot be read becomes a card
/// with its error. The read changes nothing. It is kept for a few seconds and shared by every open tab, because the page
/// asks again for as long as it is open.
/// </summary>
public sealed class OverviewOperations(WebUiOptions options, ProjectScopes scopes, TaskOperations tasks)
{
    /// <summary>A read younger than this is given as it is.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(5);

    /// <summary>A read younger than this is given at once while the next one is made behind it.</summary>
    private static readonly TimeSpan Usable = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private (OverviewView View, DateTimeOffset At, int Version)? _kept;
    private (Task<OverviewView> Task, int Version)? _reading;
    private int _version;

    /// <summary>Something changed on this site: the kept read is no longer given.</summary>
    public void Changed()
    {
        lock (_gate)
        {
            _version++;
        }
    }

    public Task<OverviewView> GetAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            var kept = _kept is { } k && k.Version == _version ? _kept : null;
            var age = kept is { } some ? options.Clock.GetUtcNow() - some.At : TimeSpan.MaxValue;
            if (age < Fresh)
            {
                return Task.FromResult(kept!.Value.View);
            }

            if (_reading is not { } reading || reading.Version != _version || reading.Task.IsCompleted)
            {
                var version = _version;
                // The read is shared, so the request that started it does not cancel it for the others.
                reading = (Task.Run(() => ReadAsync(version), CancellationToken.None), version);
                _reading = reading;
            }

            return age < Usable ? Task.FromResult(kept!.Value.View) : reading.Task.WaitAsync(ct);
        }
    }

    private async Task<OverviewView> ReadAsync(int version)
    {
        var at = options.Clock.GetUtcNow();
        var records = new ProjectRegistry(options.Workspace).List();
        var read = await Task.WhenAll(records.Select(p => Task.Run(() => CardAsync(p, CancellationToken.None)))).ConfigureAwait(false);
        // Every project lists the alerts of the whole workspace: each one is shown once, above the cards.
        IReadOnlyList<OverviewNeed> alerts = [.. read.SelectMany(r => r.Alerts).GroupBy(a => (a.Kind, a.Id)).Select(g => g.First()).OrderBy(a => a.CreatedAt)];
        var cards = read.Select(r => r.Card).ToList();
        var view = new OverviewView(ProjectOverviewRules.Order(cards), ProjectOverviewRules.TotalsOf(cards, alerts.Count), alerts);
        lock (_gate)
        {
            if (version == _version)
            {
                _kept = (view, at, version);
            }
        }

        return view;
    }

    private async Task<(ProjectOverview Card, IReadOnlyList<OverviewNeed> Alerts)> CardAsync(ProjectRecord record, CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(record.DisplayName) ? record.Key : record.DisplayName;
        try
        {
            var scope = scopes.Get(record.Key);
            var config = scope.Settings.Read().Config;
            var now = options.Clock.GetUtcNow();
            var state = new PoolStateStore(scope.Workspace, record.Key);
            var refs = new LocalTaskService(scope.Workspace, record.Key).Refs()
                .Where(t => !t.Labels.Contains(TrackerImportService.GroupLabel, StringComparer.OrdinalIgnoreCase)).ToList();
            var total = refs.Count;
            var closed = refs.Count(t => t.Closed);

            // One key for pool, slots and titles: the id the pool knows a task by.
            var byId = new Dictionary<string, LocalTaskRef>(StringComparer.Ordinal);
            foreach (var t in refs)
            {
                byId[PoolOperations.PoolIdOf(scope, t)] = t;
            }

            var closedIds = byId.Where(p => p.Value.Closed).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
            var list = scope.CreateStoredList();

            var alive = TaskOperations.PoolAlive(scope, state);
            var pause = state.CurrentPause();
            var personPause = pause is not null && PoolStateStore.IsPersonPause(pause);
            var slots = state.Slots().Where(s => alive || s.State != "running").ToList();
            var working = slots.Where(s => s.State == "running").ToList();
            var (waiting, onHold) = await QueueCountsAsync(scope, state, config, slots, pause, list, closedIds, now, ct).ConfigureAwait(false);
            var inbox = await tasks.InboxAsync(scope, ct, null, withoutWaiting: true, list).ConfigureAwait(false);
            // A parked record of a closed task stays until the Inbox is opened; here it is only left out.
            var local = record.TaskSource == ProjectRegistry.LocalSource;
            inbox = [.. inbox.Where(i => i.Kind != InboxKinds.Parked || (!closedIds.Contains(i.Id) && (!local || byId.ContainsKey(i.Id))))];
            var needs = inbox.Where(i => !ProjectOverviewRules.IsWorkspaceAlert(i.Kind)).ToList();
            var alerts = inbox.Where(i => ProjectOverviewRules.IsWorkspaceAlert(i.Kind)).Select(i => NeedOf(record.Key, i)).ToList();
            var cardState = ProjectOverviewRules.StateOf(closed, total, alive, personPause);
            var missing = await MissingSchedulesOfAsync(scope, ct).ConfigureAwait(false);
            var card = new ProjectOverview(record.Key, name)
            {
                MissingSchedules = [.. missing.Select(m => m.Description)],
                ReinstallCommand = missing.Count > 0 ? Autopilot.Core.Scheduling.MissingSchedules.ReinstallCommand(record.Key) : null,
                State = cardState,
                Closed = closed,
                Total = total,
                NeedCount = needs.Count,
                Needs = [.. needs.Take(ProjectOverviewRules.MaxNeeds).Select(i => NeedOf(record.Key, i))],
                Pool = new OverviewPool(working.Count, waiting, onHold, ReadyToMerge(scope, config, closedIds), now),
                Slots = [.. working.Select(s => new OverviewSlot(
                    byId.TryGetValue(s.WorkItemId, out var t) ? t.Number.ToString(System.Globalization.CultureInfo.InvariantCulture) : s.WorkItemId,
                    t?.Title ?? s.WorkItemId, s.Stage, Math.Max(0, (int)(now - (s.StageSince ?? s.Since)).TotalMinutes)))],
                LastRun = scope.AgentRuns.LastActivity(),
                Action = ProjectOverviewRules.ActionOf(cardState, waiting),
            };
            return (card, alerts);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (new ProjectOverview(record.Key, name) { Error = ex.Message }, []);
        }
    }

    /// <summary>Stored schedules without a job in the scheduler. A scheduler that cannot be asked is no reason to hide the card.</summary>
    private async Task<IReadOnlyList<Autopilot.Core.Scheduling.MissingSchedule>> MissingSchedulesOfAsync(ProjectScope scope, CancellationToken ct)
    {
        try
        {
            var scheduler = options.Scheduler ?? (OperatingSystem.IsWindows() ? new Autopilot.Core.Scheduling.WindowsTaskScheduler() : new Autopilot.Core.Scheduling.CronScheduler());
            return await Autopilot.Core.Scheduling.MissingSchedules.FindAsync(scope.Workspace, scope.Project.Key, scheduler, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or WorkspaceException)
        {
            return [];
        }
    }

    /// <summary>How many queued tasks wait for something else and how many wait for you, as the Pool page counts them.</summary>
    private static async Task<(int Waiting, int OnHold)> QueueCountsAsync(ProjectScope scope, PoolStateStore state, AutopilotConfig config,
        IReadOnlyList<PoolSlot> slots, PoolPause? pause, WorkItemListService list, IReadOnlySet<string> closed,
        DateTimeOffset now, CancellationToken ct)
    {
        var parked = state.Parked();
        var queued = scope.Pool.List().Select(e => e.WorkItemId).Concat(parked.Select(p => p.WorkItemId)).ToHashSet(StringComparer.Ordinal);
        if (queued.Count == 0)
        {
            return (0, 0);
        }

        // Only the queued tasks are read in full: their triage says whom they wait for.
        var items = await QueuedItemsAsync(scope, queued, ct).ConfigureAwait(false);
        var entries = (await list.ListAsync(items, ct).ConfigureAwait(false)).ToDictionary(e => e.Id, StringComparer.Ordinal);
        var queue = PoolOperations.QueueOf(scope, state, parked, entries, closed);
        var events = new PoolRunEventStore(scope.Workspace, scope.Project.Key);
        var runId = events.LatestRunId();
        var runEvents = runId is null ? [] : events.Read(runId);
        var merged = PoolOperations.MergedOf(PoolOperations.Integration(scope, config).Info(), Releases(scope, config), events, runEvents);
        var left = queue.Where(q => !merged.Contains(q.Id)).ToList();
        var counts = PoolWaiting.Count(PoolOperations.WaitingOf(config.Pool, state, left, parked, slots, pause, now));
        return (counts.OtherTask + counts.Slot + counts.Pool, counts.You);
    }

    private static Task<IReadOnlyList<WorkItem>> QueuedItemsAsync(ProjectScope scope, IReadOnlySet<string> ids, CancellationToken ct)
    {
        if (scope.LocalTasks is { } local)
        {
            // One query for all of them: a read per task opens the database once each.
            return Task.FromResult<IReadOnlyList<WorkItem>>([.. local.List(includeClosed: false).Where(t => ids.Contains(t.Id)).Select(LocalTaskWorkItemSource.ToItem)]);
        }

        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<WorkItem>>([.. ProjectScope.StoredCopies(new LocalTaskService(scope.Workspace, scope.Project.Key)).Where(i => ids.Contains(i.Id))]);
    }

    private static List<ReleaseIntegrationView> Releases(ProjectScope scope, AutopilotConfig config) =>
        [.. IntegrationService.StoredReleases(scope.Workspace, scope.Project.Key)
            .Select(r => new ReleaseIntegrationView(r.Release, PoolOperations.Integration(scope, config, r.Release).Info()))];

    /// <summary>The drafts and rated pull requests the Pool page lists as waiting, each task once.</summary>
    private static int ReadyToMerge(ProjectScope scope, AutopilotConfig config, IReadOnlySet<string> closed)
    {
        var ratings = new ChangeRatingStore(scope.Workspace.ProjectFolder(scope.Project.Key));
        var lastRuns = scope.Runs.LastRuns();
        if (ratings.All().Count == 0 && !lastRuns.Values.Any(DraftPublishing.IsLocalDraft))
        {
            return 0;
        }

        var integrated = PoolOperations.Integration(scope, config).Info().Merges
            .Concat(Releases(scope, config).SelectMany(r => r.Integration.Merges)).Select(m => m.WorkItemId).ToHashSet(StringComparer.Ordinal);
        var none = new Dictionary<string, string>();
        var drafts = PoolPublisherView.For(config, lastRuns.Values, integrated.Concat(closed).ToHashSet(StringComparer.Ordinal), none).LocalDrafts.Select(d => d.Id);
        var merged = integrated.Concat(new PoolRunEventStore(scope.Workspace, scope.Project.Key).MergedTaskIds()).Concat(closed).ToHashSet(StringComparer.Ordinal);
        return drafts.Concat(PoolRatingView.For(ratings, merged, none).Select(r => r.Id)).Distinct(StringComparer.Ordinal).Count();
    }

    private static OverviewNeed NeedOf(string key, InboxItem item)
    {
        var tone = ProjectOverviewRules.ToneOf(item);
        var k = Uri.EscapeDataString(key);
        var id = Uri.EscapeDataString(item.Id);
        var href = item.Kind switch
        {
            InboxKinds.Parked => $"#/p/{k}/tasks/{id}",
            InboxKinds.Question => $"#/p/{k}/inbox/{id}",
            _ => $"#/p/{k}/inbox",
        };
        var aboutTask = item.Kind is InboxKinds.Question or InboxKinds.Parked or InboxKinds.Done or InboxKinds.AcceptanceRemoval or InboxKinds.Report or InboxKinds.Flaky;
        return new OverviewNeed(item.Kind, item.Id, item.Title, item.CreatedAt, ProjectOverviewRules.LabelOf(item, tone), tone, ProjectOverviewRules.ButtonOf(item), href,
            aboutTask ? "#" + item.Id : null);
    }
}
