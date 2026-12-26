using Autopilot.Core.Onboarding;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>The routes of the decision records (ADR files).</summary>
internal static class DecisionRoutes
{
    public static void Map(RouteGroupBuilder project)
    {
        // ----- decisions: ADR files in adr.path; changes go to the kb/updates branch and its draft pull request -----
        var decisions = project.MapGroup("/decisions");
        decisions.MapGet("/", async (string key, ProjectScopes p, CancellationToken ct) =>
        {
            var view = await KbUpdateFlow.ViewAsync(p.Get(key), ct).ConfigureAwait(false);
            return KbUpdateFlow.With(view, await DecisionRecords.ListAsync(view.Scope, ct, view.PullRequestMode).ConfigureAwait(false));
        });
        decisions.MapGet("/record", (string key, string? file, ProjectScopes p, CancellationToken ct) => KbUpdateFlow.ReadAsync(p.Get(key), ct, v => DecisionRecords.Read(v.Scope, file)));
        decisions.MapPost("/record", async (string key, AdrBody b, ProjectScopes p, CancellationToken ct) =>
            Results.Created($"/api/projects/{key}/decisions/record", await KbUpdateFlow.SaveAsync(p.Get(key), $"add decision record {b.Title}", s => DecisionRecords.Create(s, b), ct)));
        decisions.MapPut("/record", (string key, AdrBody b, ProjectScopes p, CancellationToken ct) =>
            KbUpdateFlow.SaveAsync(p.Get(key), $"update decision record {b.File}", s => DecisionRecords.Update(s, b), ct));
        decisions.MapPost("/supersede", (string key, AdrBody b, ProjectScopes p, CancellationToken ct) =>
            KbUpdateFlow.SaveAsync(p.Get(key), $"supersede decision record {b.File}", s => DecisionRecords.Supersede(s, b), ct));
        decisions.MapDelete("/record", (string key, string? file, string? version, ProjectScopes p, CancellationToken ct) =>
            KbUpdateFlow.SaveAsync(p.Get(key), $"delete decision record {file}", s => DecisionRecords.Delete(s, file, version), ct));
    }
}
