using Autopilot.Core.Onboarding;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>The routes of the automations (prompts that run on a schedule).</summary>
internal static class AutomationRoutes
{
    public static void Map(RouteGroupBuilder project)
    {
        // ----- automations: prompts that run on a schedule (task 585) -----
        var schedules = project.MapGroup("/schedules");
        schedules.MapGet("/", (string key, ProjectScopes p, ScheduleOperations o, CancellationToken ct) => o.ListAsync(p.Get(key), ct));
        schedules.MapPost("/", async (string key, PromptScheduleBody b, ProjectScopes p, ScheduleOperations o, CancellationToken ct) =>
            Results.Created($"/api/projects/{key}/schedules/{b.Id}", await o.CreateAsync(p.Get(key), b, ct).ConfigureAwait(false)));
        schedules.MapGet("/import", (string key, ProjectScopes p, ScheduleOperations o) => o.ImportCandidates(p.Get(key)));
        schedules.MapPost("/import", (string key, ScheduleImportBody b, ProjectScopes p, ScheduleOperations o) => o.Import(p.Get(key), b.TaskIds));
        schedules.MapGet("/{id}", (string key, string id, ProjectScopes p, ScheduleOperations o) => o.Get(p.Get(key), id));
        schedules.MapPut("/{id}", (string key, string id, PromptScheduleBody b, ProjectScopes p, ScheduleOperations o, CancellationToken ct) => o.UpdateAsync(p.Get(key), id, b, ct));
        schedules.MapPost("/{id}/on", (string key, string id, ProjectScopes p, ScheduleOperations o, CancellationToken ct) => o.SetEnabledAsync(p.Get(key), id, true, ct));
        schedules.MapPost("/{id}/off", (string key, string id, ProjectScopes p, ScheduleOperations o, CancellationToken ct) => o.SetEnabledAsync(p.Get(key), id, false, ct));
        schedules.MapPost("/{id}/run", (string key, string id, ProjectScopes p, ScheduleOperations o) => o.Run(p.Get(key), id));
        schedules.MapDelete("/{id}", (string key, string id, ProjectScopes p, ScheduleOperations o, CancellationToken ct) => o.DeleteAsync(p.Get(key), id, ct));
        schedules.MapGet("/{id}/runs/{runId:long}/log", (string key, string id, long runId, ProjectScopes p, ScheduleOperations o) => o.Log(p.Get(key), id, runId));
    }
}
