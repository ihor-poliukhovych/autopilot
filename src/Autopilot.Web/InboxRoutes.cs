using Autopilot.Core.Onboarding;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>The routes of the Inbox, the releases, the switcher counters and the sync log.</summary>
internal static class InboxRoutes
{
    public static void Map(RouteGroupBuilder project)
    {
        project.MapGet("/inbox", (string key, string? release, ProjectScopes p, TaskOperations t, CancellationToken ct) =>
        {
            var scope = p.Get(key);
            return t.InboxAsync(scope, ct, release, withoutWaiting: scope.ServesKeptList);
        });
        // Task signals are apart from the list above, so they are in no "waits for you" count (task 830).
        project.MapGet("/inbox/for-you", (string key, string? release, ProjectScopes p, TaskOperations t, CancellationToken ct) => t.InboxForYouAsync(p.Get(key), ct, release));
        project.MapGet("/inbox/signals",(string key, string? release, ProjectScopes p, TaskOperations t, CancellationToken ct) => t.InboxSignalsAsync(p.Get(key), ct, release));
        project.MapPost("/inbox/signals/{id}/dismiss", (string key, string id, SignalDismissBody b, ProjectScopes p, TaskOperations t) =>
        {
            t.DismissSignal(p.Get(key), id, b.Kind, b.Head);
            return Results.Ok(new { dismissed = true });
        });
        project.MapGet("/releases", (string key, ProjectScopes p, TaskOperations t, CancellationToken ct) => t.ReleasesAsync(p.Get(key), ct));
        project.MapPut("/releases", (string key, ReleasesBody b, ProjectScopes p, TaskOperations t, CancellationToken ct) => t.SaveReleasesAsync(p.Get(key), b, ct));
        // The switcher's small counters: what waits for a person (the Inbox list) and what the pool runs now.
        project.MapGet("/counts", async (string key, string? release, ProjectScopes p, TaskOperations t, CancellationToken ct) =>
        {
            var scope = p.Get(key);
            // The switcher sends each project's own selection; "current" and an unknown name are resolved here.
            var selected = t.ResolveRelease(scope, release);
            // Never waits for the tracker: the cached list or the stored copies answer, and a missing list is read in the background.
            var inbox = await t.InboxAsync(scope, ct, selected, withoutWaiting: true).ConfigureAwait(false);
            return new { inbox = inbox.Count, running = await t.PoolRunningInReleaseAsync(scope, selected, ct, withoutWaiting: true).ConfigureAwait(false) };
        });
        // #857: a schedule, sync, report or self-update item can be dismissed, and the dismiss undone.
        project.MapPost("/inbox/at-removal/{id}/confirm", async (string key, string id, ConfirmRemovalBody? b, ProjectScopes p, PoolOperations o, CancellationToken ct) =>
            new { confirmed = await o.ConfirmAcceptanceRemovalAsync(p.Get(key), id, b?.ByMaster ?? false, b?.Reason, ct).ConfigureAwait(false) });
        // ADR 0279: an issue without a configured label becomes a task only by this click.
        project.MapPost("/inbox/skipped-issue/{number:int}/import", (string key, int number, ProjectScopes p, CancellationToken ct) => TaskOperations.ImportSkippedIssueAsync(p.Get(key), number, ct));
        project.MapPost("/inbox/skipped-issue/{number:int}/ignore", (string key, int number, ProjectScopes p) => TaskOperations.IgnoreSkippedIssue(p.Get(key), number));
        project.MapPost("/inbox/{kind}/{id}/dismiss", (string key, string kind, string id, ProjectScopes p, TaskOperations t, CancellationToken ct) => t.DismissInboxItemAsync(p.Get(key), kind, id, ct));
        project.MapPost("/inbox/{kind}/{id}/restore", (string key, string kind, string id, ProjectScopes p) => TaskOperations.RestoreInboxItem(p.Get(key), kind, id));
        project.MapGet("/inbox/master-weekly", (string key, ProjectScopes p, TaskOperations t) => t.MasterWeekly(p.Get(key)));
        project.MapGet("/inbox/master-review", (string key, ProjectScopes p, TaskOperations t) => t.MasterReviewState(p.Get(key)));
        project.MapPost("/inbox/master-review", (string key, MasterReviewBody? b, ProjectScopes p, TaskOperations t, CancellationToken ct) => t.StartMasterReviewAsync(p.Get(key), b?.Id, ct));
        project.MapGet("/inbox/report/{id}", (string key, string id, ProjectScopes p) => TaskOperations.InboxReport(p.Get(key), id));
        project.MapGet("/inbox/answered", (string key, bool? all, ProjectScopes p, TaskOperations t, CancellationToken ct) => t.InboxAnsweredAsync(p.Get(key), ct, all == true));

        // The last deliveries of the sync.onChange command, newest first (the project Settings page).
        project.MapGet("/sync/log", (string key, ProjectScopes p) =>
        {
            var scope = p.Get(key);
            var outbox = new Autopilot.Core.Sync.SyncOutbox(Autopilot.Core.Local.ProjectPaths.SyncOutboxFolder(scope.Project.RepositoryFolder, scope.DataFolder));
            return Autopilot.Core.Sync.SyncLog.Last(outbox, 20, scope.LocalTasks ?? new Autopilot.Core.Tasks.LocalTaskService(scope.Workspace, scope.Project.Key));
        });
    }
}
