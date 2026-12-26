using Autopilot.Core.Onboarding;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>The routes of the knowledge base: proposals, entries, the project skill and Ask.</summary>
internal static class KnowledgeRoutes
{
    public static void Map(RouteGroupBuilder project)
    {
        // ----- knowledge base proposals -----
        var kb = project.MapGroup("/kb/proposals");
        kb.MapGet("/", (string key, ProjectScopes p, KbOperations k, CancellationToken ct) => k.PendingAsync(p.Get(key), ct));
        kb.MapPost("/{id:long}/accept", (string key, long id, ProjectScopes p, KbOperations k, CancellationToken ct) => k.AcceptAsync(p.Get(key), id, ct));
        kb.MapPost("/{id:long}/reject", (string key, long id, ProjectScopes p, KbOperations k) => k.Reject(p.Get(key), id));
        kb.MapPost("/{id:long}/refresh", (string key, long id, ProjectScopes p, KbOperations k, CancellationToken ct) => k.RefreshAsync(p.Get(key), id, ct));
        kb.MapGet("/{id:long}/edit", (string key, long id, ProjectScopes p, KbOperations k, CancellationToken ct) => k.EditAsync(p.Get(key), id, ct));
        kb.MapPost("/{id:long}/edit-accept", (string key, long id, EditAcceptBody b, ProjectScopes p, KbOperations k, CancellationToken ct) => k.EditAcceptAsync(p.Get(key), id, b.Text, b.Version, ct));

        MapReads(project);
        MapWrites(project);
    }

    private static void MapReads(RouteGroupBuilder project)
    {
        // ----- knowledge base: reads show what is pending in the kb/updates pull request (ADR 0030) -----
        // The tree also carries the proposals count, so the page draws its list from one request. refresh=true is the page's
        // "Check the pull request again": the view is computed anew and the pull request host is asked.
        project.MapGet("/kb/tree", async (string key, bool? refresh, ProjectScopes p, KbOperations k, CancellationToken ct) =>
        {
            var scope = p.Get(key);
            var view = await KbUpdateFlow.KnowledgeViewAsync(scope, ct, refresh == true).ConfigureAwait(false);
            var tree = KbUpdateFlow.With(view, KnowledgeReader.Tree(view.Scope, k.PendingCount(scope), view.At, KbWorkspaceStore.Describe(scope, view.PullRequestMode)));

            // The person's knowledge folder (ADR 0274): only with kb.folder set, and read fresh here, not taken from the cached view.
            return KbUpdateFlow.WithFolder(tree, KnowledgeFolderPages.Group(scope));
        });
        // A POST, so only the UI page can make the server look at a folder (SessionGuard guards changing methods only).
        project.MapPost("/kb/folder-check", (string key, KbFolderCheckBody b, ProjectScopes p) => KnowledgeFolderPages.Check(p.Get(key), b.Path));
        project.MapGet("/kb/entry", (string key, string? path, ProjectScopes p, CancellationToken ct) =>
        {
            var scope = p.Get(key);
            return KbUpdateFlow.ReadKnowledgeAsync(scope, ct, v => KnowledgeFolderPages.IsFolderPath(path) ? KnowledgeFolderPages.Entry(scope, path) : KnowledgeReader.Entry(v.Scope, path));
        });
        project.MapGet("/kb/search", (string key, string? q, string? kind, int? limit, ProjectScopes p, CancellationToken ct) => KbUpdateFlow.ReadKnowledgeAsync(p.Get(key), ct, v => KnowledgeSearch.Search(v.Scope, q, kind, limit)));

        // The project skill: one document next to the settings that every agent of the project gets. Never committed or pushed.
        project.MapGet("/kb/project-skill", (string key, ProjectScopes p) => ProjectSkillPage.Get(p.Get(key)));
        project.MapPut("/kb/project-skill", (string key, ProjectSkillBody b, ProjectScopes p) => ProjectSkillPage.Save(p.Get(key), b));

        // Ask: one read-only Sonnet run (kb_search and kb_read only). Saves nothing; the browser's abort cancels it.
        project.MapPost("/kb/ask", (string key, KbAskBody? b, ProjectScopes p, WebUiOptions o, CancellationToken ct) => KbAskEndpoint.HandleAsync(key, b, p, o, ct));
    }

    private static void MapWrites(RouteGroupBuilder project)
    {
        // ----- knowledge base: writes go to the kb/updates branch and its draft pull request, or stay uncommitted without a remote -----
        // Starter entries: written once per project, never over a file that exists (see KnowledgeStarters).
        project.MapPost("/kb/starters", (string key, ProjectScopes p) => new { created = KbWorkspaceStore.IsActive(p.Get(key)) ? (IReadOnlyList<string>)[] : KnowledgeStarters.EnsureCreated(p.Get(key)) });
        project.MapPost("/kb/entry", async (string key, KnowledgeBody b, ProjectScopes p, CancellationToken ct) =>
            Results.Created($"/api/projects/{key}/kb/entry?path={Uri.EscapeDataString(b.Path ?? string.Empty)}",
                KnowledgeHomePages.IsHomePath(b.Path) ? KnowledgeHomePages.Create(p.Get(key), b) : await KbUpdateFlow.SaveKnowledgeAsync(KnowledgeFolderPages.RejectWrite(p.Get(key), b.Path), $"add knowledge entry {b.Path}", s => KnowledgeWriter.Create(s, b), ct)));
        project.MapPut("/kb/entry", async (string key, KnowledgeBody b, ProjectScopes p, CancellationToken ct) =>
            KnowledgeHomePages.IsHomePath(b.Path)
                ? KnowledgeHomePages.Update(p.Get(key), b)
                : await KbUpdateFlow.SaveKnowledgeAsync(KnowledgeFolderPages.RejectWrite(p.Get(key), b.Path), $"update knowledge entry {b.Path}", s => KnowledgeWriter.Update(s, b), ct));
        project.MapDelete("/kb/entry", async (string key, string? path, string? version, ProjectScopes p, CancellationToken ct) =>
            KnowledgeHomePages.IsHomePath(path)
                ? KnowledgeHomePages.Delete(p.Get(key), path, version)
                : await KbUpdateFlow.SaveKnowledgeAsync(KnowledgeFolderPages.RejectWrite(p.Get(key), path), $"delete knowledge entry {path}", s => KnowledgeWriter.Delete(s, path, version), ct));
    }
}
