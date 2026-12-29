using Autopilot.Core.Onboarding;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>The routes of the project list and the add-project wizard.</summary>
internal static class WizardRoutes
{
    public static void Map(RouteGroupBuilder api)
    {
        // ----- projects and the wizard -----
        api.MapGet("/projects", (WebUiOptions o) => new ProjectRegistry(o.Workspace).List().Select(Endpoints.Summary));
        api.MapPost("/wizard/defaults", (FolderBody b, SetupService s, CancellationToken ct) => s.DefaultsAsync(b.Folder ?? string.Empty, b.BaseBranch, ct));
        api.MapPost("/wizard/analyze", (FolderBody b, SetupService s, CancellationToken ct) => s.AnalyzeAsync(b.Folder ?? string.Empty, ct));
        api.MapPost("/wizard/proposal", (FolderBody b, SetupService s, CancellationToken ct) => s.ProposalAsync(b.Folder ?? string.Empty, ct));
        api.MapPost("/wizard/naming", (NamingBody b) => SetupService.NamingPreviewOf(b));
        api.MapPost("/wizard/repo-assets", (FolderBody b) => SetupService.RepoAssetsOf(b.Folder ?? string.Empty));
        api.MapPost("/wizard/style-facts", (FolderBody b) => SetupService.StyleFactsOf(b.Folder ?? string.Empty));
        api.MapPost("/wizard/check",(StepBody b, SetupService s, CancellationToken ct) => s.CheckAsync(b.Step, b.Draft, ct, b.Force));
        // Add a project from a git URL: the proposed parent folder, the clone (a background job) and its state.
        api.MapGet("/wizard/clone-defaults", (CloneJobs c) => new { parent = c.ProposedParent() });
        api.MapPost("/wizard/clone", (CloneBody b, CloneJobs c) => c.Start(b.Url, b.Parent));
        api.MapGet("/wizard/clone/{id}", (string id, CloneJobs c) => c.Get(id) is { } view ? Results.Ok(view) : Results.NotFound(new { error = "There is no such clone." }));
        api.MapPost("/wizard/models", (ProjectDraft draft, SetupService s) => s.EffectiveModels(draft));
        api.MapGet("/pipelines", () => PipelineChoices.Build(null));
        // The step names, their order and the old names that read as them: the one list the scripts use (ADR 0095).
        api.MapGet("/pipeline/steps", () => PipelineSteps.Registry());
        api.MapGet("/models/known", () => Autopilot.Core.Models.KnownModels.Default.Ids);
        api.MapPost("/wizard/azure-devops/preview", (PreviewBody b, SetupService s, CancellationToken ct) => s.PreviewAsync(b.Draft, b.Skip ?? 0, ct));
        api.MapPost("/wizard/azure-devops/account", (ProjectDraft draft, SetupService s, CancellationToken ct) => s.AccountAsync(draft, ct));
        api.MapPost("/projects", async (ProjectDraft draft, SetupService s, OnboardingOperations ops, ProjectScopes p, CancellationToken ct) =>
        {
            var created = await s.CreateAsync(draft, ct).ConfigureAwait(false);
            // ADR 0119: the onboarding analysis starts by itself when the repository has no style rule and the budget allows one run.
            try
            {
                ops.StartAutomatic(p.Get(draft.Key));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // The project is already created; a person can start the analysis from the checklist.
            }

            return Results.Created($"/api/projects/{draft.Key}", created);
        });
    }
}
