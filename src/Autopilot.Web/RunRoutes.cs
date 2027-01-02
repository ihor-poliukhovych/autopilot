using Autopilot.Core.Onboarding;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>The routes of runs and jobs: details, diffs, line comments, rework, jobs and logs.</summary>
internal static class RunRoutes
{
    public static void Map(RouteGroupBuilder project)
    {
        // ----- runs and jobs -----
        project.MapGet("/runs", (string key, ProjectScopes p, RunOperations r, CancellationToken ct) => r.OverviewAsync(p.Get(key), ct));
        project.MapGet("/runs/{id:long}", (string key, long id, ProjectScopes p, RunOperations r, CancellationToken ct) => r.DetailAsync(p.Get(key), id, ct));
        project.MapGet("/runs/{id:long}/diff", (string key, long id, string? scope, ProjectScopes p, RunOperations r, CancellationToken ct) => r.ScopedDiffAsync(p.Get(key), id, scope, ct));
        project.MapGet("/runs/{id:long}/diff-file", (string key, long id, string? scope, string? path, int? occurrence, string? head, ProjectScopes p, RunOperations r, CancellationToken ct) => r.DiffFileAsync(p.Get(key), id, scope, path, occurrence ?? 0, head, ct));
        project.MapGet("/runs/{id:long}/diff-context", (string key, long id, string? path, int first, int last, string? head, ProjectScopes p, RunOperations r, CancellationToken ct) => r.DiffContextAsync(p.Get(key), id, path, first, last, head, ct));
        project.MapGet("/runs/{id:long}/system-diff", (string key, long id, ProjectScopes p, HttpContext http) =>
        {
            var scope = p.Get(key);
            var run = scope.Runs.Get(id) ?? throw new NotFoundException($"There is no run {id}.");
            string file;
            try
            {
                file = Autopilot.Core.Diff.SystemDiffGenerator.PagePath(
                    Autopilot.Core.Local.ProjectPaths.RunFolder(scope.Project.RepositoryFolder, run.WorkItemId, scope.DataFolder));
            }
            catch (ArgumentException)
            {
                throw new NotFoundException($"Run {id} has no system diff page.");
            }

            if (!File.Exists(file))
            {
                throw new NotFoundException($"Run {id} has no system diff page.");
            }

            http.Response.Headers.ContentSecurityPolicy = $"default-src 'none'; script-src {Autopilot.Core.Diff.SystemDiffGenerator.ScriptSource}; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'self'";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Content(File.ReadAllText(file), "text/html; charset=utf-8");
        });
        project.MapGet("/tasks/{id}/mockup", async (string key, string id, ProjectScopes p, HttpContext http, CancellationToken ct) =>
        {
            var html = await TaskMockups.ReadAsync(p.Get(key), id, ct).ConfigureAwait(false)
                ?? throw new NotFoundException($"Task {id} has no mockup on its branches.");
            http.Response.Headers.ContentSecurityPolicy = TaskMockups.Policy;
            http.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Content(html, "text/html; charset=utf-8");
        });
        project.MapGet("/tasks/{id}/repo-file", async (string key, string id, string? path, ProjectScopes p, HttpContext http, CancellationToken ct) =>
        {
            var file = await TaskRepoFiles.ReadAsync(p.Get(key), id, path, ct).ConfigureAwait(false)
                ?? throw new NotFoundException($"Task {id} does not link to that file, or it is not in the repository.");
            if (file.Content is null)
            {
                return Results.Json(new { error = $"The file is larger than {TaskAttachments.MaxBytes / (1024 * 1024)} MB." }, statusCode: StatusCodes.Status413PayloadTooLarge);
            }

            http.Response.Headers.ContentSecurityPolicy = TaskMockups.Policy;
            http.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Bytes(file.Content, file.ContentType);
        });
        MapLineComments(project);
        project.MapPost("/runs/{id:long}/decision", (string key, long id, DecisionBody b, ProjectScopes p, RunOperations r) =>
            new { recorded = r.Decide(p.Get(key), id, b.Decision ?? string.Empty) });
        project.MapGet("/jobs/{id}", (string key, string id, ProjectScopes p, RunOperations r, CancellationToken ct) => r.JobAsync(p.Get(key), id, ct));
        project.MapGet("/logs", (string key, string? path, int? kb, long? before, ProjectScopes p) =>
            LogFiles.Read(Path.Combine(p.Get(key).DataFolder, "out"), path, kb, before));
        project.MapGet("/logs/files", (string key, string? dir, ProjectScopes p) =>
            LogFiles.List(Path.Combine(p.Get(key).DataFolder, "out"), dir));
        project.MapPost("/jobs/{id}/stop", (string key, string id, ProjectScopes p, RunOperations r) => new { stopped = r.Stop(p.Get(key), id) });
    }

    private static void MapLineComments(RouteGroupBuilder project)
    {
        project.MapGet("/runs/{id:long}/diff-lines", async (string key, long id, ProjectScopes p, CancellationToken ct) =>
            await DiffLineOperations.DiffLinesAsync(p.Get(key), id, ct).ConfigureAwait(false));
        project.MapPost("/runs/{id:long}/line-comments", async (string key, long id, LineCommentBody b, ProjectScopes p, CancellationToken ct) =>
            Results.Created($"/api/projects/{key}/runs/{id}/line-comments", await DiffLineOperations.AddAsync(p.Get(key), id, b, ct).ConfigureAwait(false)));
        project.MapPost("/line-comments/{commentId}/mirror", async (string key, string commentId, ProjectScopes p, CancellationToken ct) =>
            await DiffLineOperations.MirrorAsync(p.Get(key), commentId, ct).ConfigureAwait(false));
        project.MapGet("/tasks/{taskId}/line-comments", (string key, string taskId, ProjectScopes p) => DiffLineOperations.List(p.Get(key), taskId));
        project.MapPut("/line-comments/{commentId}", (string key, string commentId, LineCommentEdit b, ProjectScopes p) =>
            DiffLineOperations.Edit(p.Get(key), commentId, b));
        project.MapDelete("/line-comments/{commentId}", (string key, string commentId, ProjectScopes p) =>
        {
            DiffLineOperations.Delete(p.Get(key), commentId);
            return Results.NoContent();
        });
        project.MapGet("/tasks/{taskId}/rework-state", (string key, string taskId, long runId, ProjectScopes p) =>
            DiffLineOperations.State(p.Get(key), taskId, runId));
        project.MapPost("/tasks/{taskId}/rework", (string key, string taskId, ReworkBody b, ProjectScopes p, WebUiOptions o) =>
            Results.Accepted(null, DiffLineOperations.StartRework(p.Get(key), o, taskId, b)));
    }
}
