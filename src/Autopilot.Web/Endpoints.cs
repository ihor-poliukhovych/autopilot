using Autopilot.Core.Onboarding;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

public sealed record TaskBody(string? Title, string? Body, string[]? Labels)
{
    /// <summary>Write paths, stored in the text's "Paths:" line. Null leaves them; an empty list removes the line.</summary>
    public string[]? Paths { get; init; }

    /// <summary>Parent task number; 0 clears the parent; null leaves it.</summary>
    public int? Parent { get; init; }

    /// <summary>"open" or "closed"; null leaves it.</summary>
    public string? State { get; init; }

    /// <summary>The version the editor loaded. When it differs from the stored one the save is refused with 409.</summary>
    public int? Version { get; init; }
}

public sealed record TextBody(string? Text);

/// <summary>Which task signal to dismiss: its kind and its head (null when it had none).</summary>
public sealed record SignalDismissBody(string? Kind, string? Head = null);

/// <summary>The optional body of a master review: the one question to review; without it, all eligible ones.</summary>
public sealed record MasterReviewBody(string? Id);

public sealed record TrustedSiteBody(string? Host);

/// <summary>Who confirms an acceptance test removal (ADR 0257): the pool master states its reason; empty means a person.</summary>
public sealed record ConfirmRemovalBody(bool ByMaster = false, string? Reason = null);

/// <summary>An answer; <paramref name="Option"/> is the 1-based number of the option it picks, so the server can apply that option's action.</summary>
public sealed record AnswerBody(string? Text, int? Option = null, bool? PostToTracker = null, string? Host = null);

public sealed record IdBody(string? Id);

/// <summary>The body of "verified on dev / prod": <c>stage</c> is "dev" or "prod".</summary>
public sealed record VerifyBody(string? Stage);

public sealed record ParentBody(int? ParentId);

public sealed record GroupingBody(Autopilot.Core.Tasks.GroupChoice[]? Groups);

public sealed record MoveBody(int Position);

public sealed record LimitBody(int? Limit, bool? Resume = null, string? Release = null);

public sealed record LinkBody(string? Task, string? DependsOn, string? Reason);

public sealed record LinksBody(IReadOnlyList<LinkBody>? Links);

public sealed record ScheduleBody(string? At, int? Limit, bool Confirmed, string? Repeat = null, string? Until = null, bool? Unattended = null);

public sealed record DecisionBody(string? Decision);

/// <summary><paramref name="Force"/> only turns reuse off ("Run the checks again"); nothing in the body can turn it on.</summary>
public sealed record StepBody(int Step, ProjectDraft Draft, bool Force = false);

public sealed record PreviewBody(ProjectDraft Draft, int? Skip);

public sealed record ImportBody(bool DryRun, int? Limit, string? Release = null);

public sealed record FolderBody(string? Folder, string? BaseBranch);
public sealed record CloneBody(string? Url, string? Parent);

public sealed record NameBody(string? DisplayName);

public sealed record ContextFileBody(string? Path, string? Text);

/// <summary>
/// Every route of the UI. This class is the list of the route classes (<c>*Routes</c>), in order; each handler calls
/// one service method and returns its result; the rules live in the services and in the core library. The pool
/// routes are here.
/// </summary>
internal static class Endpoints
{
    public static void Map(WebApplication app)
    {
        ProjectScope.Logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Autopilot.Web.Tracker");
        KbUpdateFlow.Logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Autopilot.Web.Knowledge");
        var api = app.MapGroup("/api");

        AccountRoutes.Map(api);
        WizardRoutes.Map(api);
        var project = api.MapGroup("/projects/{key}");
        ProjectRoutes.Map(api, project);
        TaskRoutes.Map(project);
        InboxRoutes.Map(project);
        KnowledgeRoutes.Map(project);
        DecisionRoutes.Map(project);
        MapPool(project);
        AutomationRoutes.Map(project);
        RunRoutes.Map(project);
        SettingsRoutes.Map(project);
    }

    private static void MapPool(RouteGroupBuilder project)
    {
        // ----- pool and the night run -----
        var pool = project.MapGroup("/pool");
        pool.MapGet("/", (string key, bool? fresh, string? release, ProjectScopes p, PoolOperations o, CancellationToken ct) => o.ListAsync(p.Get(key), ct, fresh ?? false, release));
        pool.MapPost("/", (string key, IdBody b, ProjectScopes p, PoolOperations o) => new { added = o.Add(p.Get(key), b.Id ?? string.Empty) });
        pool.MapDelete("/{id}", (string key, string id, ProjectScopes p, PoolOperations o) => new { removed = o.Remove(p.Get(key), id) });
        pool.MapPost("/{id}/move", (string key, string id, MoveBody b, ProjectScopes p, PoolOperations o) => new { moved = o.Move(p.Get(key), id, b.Position) });
        pool.MapPost("/run", (string key, LimitBody b, ProjectScopes p, PoolOperations o) => new { pid = o.RunNow(p.Get(key), b.Limit, b.Resume ?? false, b.Release) });
        pool.MapPost("/group/{id:int}/run", (string key, int id, LimitBody? b, ProjectScopes p, PoolOperations o) => new { pid = o.RunGroup(p.Get(key), id, b?.Limit, b?.Resume ?? false, b?.Release) });
        pool.MapPost("/group/{id:int}/link-plan", (string key, int id, ProjectScopes p, PoolOperations o) => o.StartLinkPlan(p.Get(key), id));
        pool.MapGet("/group/{id:int}/link-plan/{token}", (string key, int id, string token, ProjectScopes p, PoolOperations o) => o.LinkPlan(p.Get(key), id, token));
        pool.MapPost("/group/{id:int}/links", (string key, int id, LinksBody b, ProjectScopes p, PoolOperations o, CancellationToken ct) => o.ApplyLinksAsync(p.Get(key), id, b.Links, ct));
        pool.MapGet("/group/{id:int}/summary", (string key, int id, ProjectScopes p, PoolOperations o) => o.GroupSummary(p.Get(key), id));
        pool.MapGet("/schedule",(string key, ProjectScopes p, PoolOperations o, CancellationToken ct) => o.ShowAsync(p.Get(key), ct));
        pool.MapPost("/schedule/plan", (string key, ScheduleBody b, ProjectScopes p, PoolOperations o, CancellationToken ct) =>
            o.PlanAsync(p.Get(key), b, ct));
        pool.MapPost("/schedule", async (string key, ScheduleBody b, ProjectScopes p, PoolOperations o, CancellationToken ct) =>
        {
            var note = await o.SetAsync(p.Get(key), b, ct).ConfigureAwait(false);
            return await o.ShowAsync(p.Get(key), ct, note).ConfigureAwait(false);
        });
        pool.MapGet("/status", (string key, ProjectScopes p, PoolOperations o, CancellationToken ct) => o.StatusAsync(p.Get(key), ct));
        pool.MapGet("/tasks", (string key, string? scope, string? release, ProjectScopes p, PoolOperations o, CancellationToken ct) => o.TasksAsync(p.Get(key), scope, ct, release));
        pool.MapPut("/settings", (string key, PoolSettingsBody b, ProjectScopes p, PoolOperations o) => o.SaveSettings(p.Get(key), b));
        pool.MapPut("/settings/override", (string key, PoolOverrideBody b, ProjectScopes p, PoolOperations o) => o.SaveOverride(p.Get(key), b));
        pool.MapDelete("/settings/override", (string key, ProjectScopes p, PoolOperations o) => o.ClearOverride(p.Get(key)));
        pool.MapPost("/decisions/{id:long}/revert", (string key, long id, ProjectScopes p, PoolOperations o) => new { reverted = o.RevertDecision(p.Get(key), id) });
        pool.MapPost("/parked/{id}/unpark", (string key, string id, ProjectScopes p, PoolOperations o) => new { unparked = o.Unpark(p.Get(key), id) });
        pool.MapPost("/parked/{id}/retry", (string key, string id, TextBody b, ProjectScopes p, PoolOperations o) => new { retried = o.RetryParked(p.Get(key), id, b.Text) });
        pool.MapPost("/parked/{id}/close-done", (string key, string id, ProjectScopes p, PoolOperations o) => new { closed = o.CloseParked(p.Get(key), id, true) });
        pool.MapPost("/parked/{id}/close-not-needed", (string key, string id, ProjectScopes p, PoolOperations o) => new { closed = o.CloseParked(p.Get(key), id, false) });
        pool.MapPost("/parked/{id}/approve-assertions", (string key, string id, ProjectScopes p, PoolOperations o) => new { approved = o.ApproveAssertionChanges(p.Get(key), id) });
        pool.MapPost("/parked/{id}/take", (string key, string id, ProjectScopes p, PoolOperations o) => new { taken = o.TakeParked(p.Get(key), id) });
        pool.MapPost("/slots/{taskId}/stop", (string key, string taskId, ProjectScopes p, PoolOperations o) => new { stopped = o.StopSlot(p.Get(key), taskId) });
        pool.MapPost("/interrupted/{id}/put-back", (string key, string id, ProjectScopes p, PoolOperations o) => new { putBack = o.PutBack(p.Get(key), id) });
        pool.MapPost("/pause", (string key, PoolPauseBody? b, ProjectScopes p, PoolOperations o, CancellationToken ct) => o.PauseAsync(p.Get(key), b?.Now is true, ct));
        pool.MapPost("/resume", (string key, ProjectScopes p, PoolOperations o, CancellationToken ct) => o.ResumeAsync(p.Get(key), ct));
        pool.MapPost("/integration/pr", async (string key, string? release, ProjectScopes p, PoolOperations o, CancellationToken ct) =>
            new { url = await o.OpenFinalPrAsync(p.Get(key), ct, release).ConfigureAwait(false), draft = p.Get(key).Settings.Read().Config.Publisher.Draft });
        // ADR 0229: push the waiting local drafts with the current publisher. Only a click gets here; nothing publishes by itself.
        pool.MapPost("/publish-drafts", async (string key, ProjectScopes p, CancellationToken ct) =>
        {
            var scope = p.Get(key);
            var service = GitHubPublisherOperations.Drafts(scope, scope.Settings.Read().Config);
            var results = await service.PublishAllAsync(ct).ConfigureAwait(false);
            return new
            {
                published = results.Count(r => r.Status == Autopilot.Core.PullRequests.DraftPublishStatus.Published),
                results = results.Select(r => new { id = r.TaskId, status = r.Status.ToString().ToLowerInvariant(), message = r.Message, url = r.Url }),
            };
        });
        pool.MapDelete("/schedule", async (string key, ProjectScopes p, PoolOperations o, CancellationToken ct) =>
        {
            var (removed, note) = await o.RemoveScheduleAsync(p.Get(key), ct).ConfigureAwait(false);
            return new { removed, note };
        });
    }

    internal static Func<ProjectRecord, object> SummaryWith(WebUiOptions o) => p => new
    {
        p.Key,
        p.DisplayName,
        p.RepositoryFolder,
        p.BaseBranch,
        p.TaskSource,
        p.CreatedAt,
        LastActivity = LastActivityOf(o, p.Key),
    };

    private static DateTimeOffset? LastActivityOf(WebUiOptions o, string key)
    {
        try { return new Autopilot.Core.Runs.AgentRunStore(o.Workspace, key).LastActivity(); }
        catch (Exception) { return null; }
    }

    internal static object SetupWarningOf(WebUiOptions o, ProjectRecord project) => new
    {
        on = SetupWarning.ActiveTask(o.Workspace, project) is not null,
        task = SetupWarning.ActiveTask(o.Workspace, project),
    };

    internal static object Summary(ProjectRecord p) => new
    {
        p.Key,
        p.DisplayName,
        p.RepositoryFolder,
        p.BaseBranch,
        p.TaskSource,
        p.CreatedAt,
    };
}
