using Autopilot.Core.Pool;
using Autopilot.Core.PullRequests;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>
/// The home page in one read: one card per registered project. Everything comes from the workspace database and the
/// kept copies, so no project waits for its tracker; one project that cannot be read becomes a card with its error.
/// </summary>
public sealed class OverviewOperations(WebUiOptions options, ProjectScopes scopes, TaskOperations tasks)
{
    public async Task<OverviewView> GetAsync(CancellationToken ct)
    {
        var records = new ProjectRegistry(options.Workspace).List();
        var cards = await Task.WhenAll(records.Select(p => Task.Run(() => CardAsync(p, ct), ct))).ConfigureAwait(false);
        return new OverviewView(ProjectOverviewRules.Order(cards), ProjectOverviewRules.TotalsOf(cards));
    }

    private async Task<ProjectOverview> CardAsync(ProjectRecord record, CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(record.DisplayName) ? record.Key : record.DisplayName;
        try
        {
            var scope = scopes.Get(record.Key);
            var now = DateTimeOffset.UtcNow;
            var state = new PoolStateStore(scope.Workspace, record.Key);
            var all = new LocalTaskService(scope.Workspace, record.Key).List(includeClosed: true)
                .Where(t => !t.Labels.Contains(TrackerImportService.GroupLabel, StringComparer.OrdinalIgnoreCase)).ToList();
            var total = all.Count;
            var closed = all.Count(t => t.Closed);
            var titles = all.ToDictionary(t => t.ExternalId ?? t.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), t => t.Title, StringComparer.Ordinal);

            var alive = TaskOperations.PoolAlive(scope, state);
            var pause = state.CurrentPause();
            var personPause = pause is not null && PoolStateStore.IsPersonPause(pause);
            var slots = alive ? state.Slots().Where(s => s.State == "running").ToList() : [];
            var parked = state.Parked();
            var parkedIds = parked.Select(p => p.WorkItemId).ToHashSet(StringComparer.Ordinal);
            var events = new PoolRunEventStore(scope.Workspace, record.Key);
            var merged = events.MergedTaskIds().ToHashSet(StringComparer.Ordinal);
            var running = slots.Select(s => s.WorkItemId).ToHashSet(StringComparer.Ordinal);
            var waiting = scope.Pool.List().Select(e => e.WorkItemId)
                .Count(id => !merged.Contains(id) && !running.Contains(id) && !parkedIds.Contains(id) && titles.ContainsKey(id) && !IsClosed(all, id));
            var ready = ReadyToMerge(scope, merged);

            var inbox = await tasks.InboxAsync(scope, ct, null, withoutWaiting: true).ConfigureAwait(false);
            var shown = inbox.Take(ProjectOverviewRules.MaxNeeds).Select(i => NeedOf(record.Key, i)).ToList();

            var cardState = ProjectOverviewRules.StateOf(closed, total, alive, personPause);
            return new ProjectOverview(record.Key, name)
            {
                State = cardState,
                Closed = closed,
                Total = total,
                NeedCount = inbox.Count,
                Needs = shown,
                Pool = new OverviewPool(slots.Count, waiting, parked.Count, ready, now),
                Slots = [.. slots.Select(s => new OverviewSlot(s.WorkItemId, titles.GetValueOrDefault(s.WorkItemId, s.WorkItemId), s.Stage, Math.Max(0, (int)(now - (s.StageSince ?? s.Since)).TotalMinutes)))],
                LastRun = scope.AgentRuns.LastActivity(),
                Action = ProjectOverviewRules.ActionOf(cardState, waiting),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ProjectOverview(record.Key, name) { Error = ex.Message };
        }
    }

    private static bool IsClosed(IReadOnlyList<LocalTask> all, string id) =>
        all.Any(t => t.Closed && (t.ExternalId ?? t.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)) == id);

    /// <summary>Published pull requests and local drafts that wait for a person to merge them.</summary>
    private static int ReadyToMerge(ProjectScope scope, IReadOnlySet<string> merged)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in scope.Runs.LastRuns().Values.Where(DraftPublishing.IsLocalDraft))
        {
            ids.Add(r.WorkItemId);
        }

        foreach (var p in new ChangeRatingStore(scope.Workspace.ProjectFolder(scope.Project.Key)).All())
        {
            ids.Add(p.Key);
        }

        ids.ExceptWith(merged);
        return ids.Count;
    }

    private static OverviewNeed NeedOf(string key, InboxItem item)
    {
        var tone = ProjectOverviewRules.ToneOf(item);
        var k = Uri.EscapeDataString(key);
        var href = item.Kind == InboxKinds.Parked ? $"#/p/{k}/tasks/{Uri.EscapeDataString(item.Id)}" : $"#/p/{k}/inbox";
        return new OverviewNeed(item.Kind, item.Id, item.Title, item.CreatedAt, ProjectOverviewRules.LabelOf(item, tone), tone, ProjectOverviewRules.ButtonOf(item), href);
    }
}
