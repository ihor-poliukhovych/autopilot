using Autopilot.Core.Onboarding;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>The routes of one project's own page: summary, checklist, setup, models, insights, intake, onboarding and attachments.</summary>
internal static class ProjectRoutes
{
    public static void Map(RouteGroupBuilder api, RouteGroupBuilder project)
    {
        MapSummary(project);
        MapChecklist(project);
        MapSetup(project);
        MapModels(project);
        MapInsights(project);
        MapIntake(project);
        MapOnboarding(api, project);
    }

    private static void MapSummary(RouteGroupBuilder project)
    {
        project.MapGet("/", (string key, ProjectScopes p) => Endpoints.Summary(p.Get(key).Project));
        // Renames only the display name (the key, which names folders, never changes).
        project.MapPut("/name", (string key, NameBody b, ProjectScopes p, WebUiOptions o) =>
        {
            var name = (b.DisplayName ?? string.Empty).Trim();
            if (name.Length == 0 || name.Length > 80)
            {
                throw new Autopilot.Core.Workspace.WorkspaceException("The project name must be 1 to 80 characters.");
            }

            p.Get(key);
            return Endpoints.Summary(new ProjectRegistry(o.Workspace).Update(key, new ProjectUpdate(DisplayName: name)));
        });
        // Task 644: the setup warning of a project added without a passing build and test, and its turn-off.
        project.MapGet("/setup-warning", (string key, ProjectScopes p, WebUiOptions o) => Endpoints.SetupWarningOf(o, p.Get(key).Project));
        project.MapPost("/setup-warning/off", (string key, ProjectScopes p, WebUiOptions o) =>
        {
            p.Get(key);
            return Endpoints.SetupWarningOf(o, SetupWarning.TurnOff(new ProjectRegistry(o.Workspace), key));
        });
    }

    private static void MapChecklist(RouteGroupBuilder project)
    {
        // The project checklist: done is derived from existing state, skipped is stored per project in the registry settings.
        project.MapGet("/checklist", (string key, ProjectScopes p, OnboardingOperations o) => ProjectChecklist.Build(p.Get(key), o.IsAvailable));
        project.MapPost("/checklist/{id}/skip", (string key, string id, ProjectScopes p, WebUiOptions o, OnboardingOperations ops) =>
            ProjectChecklist.SetSkipped(p.Get(key), new ProjectRegistry(o.Workspace), id, skip: true, ops.IsAvailable));
        project.MapPost("/checklist/{id}/restore", (string key, string id, ProjectScopes p, WebUiOptions o, OnboardingOperations ops) =>
            ProjectChecklist.SetSkipped(p.Get(key), new ProjectRegistry(o.Workspace), id, skip: false, ops.IsAvailable));
        // Task 881: the person points at a code style document the repository already has; the path is stored, the file is only checked to exist.
        project.MapPost("/checklist/style-rule/document", (string key, StyleDocumentBody b, ProjectScopes p, WebUiOptions o, OnboardingOperations ops) =>
            ProjectChecklist.SetStyleDocument(p.Get(key), new ProjectRegistry(o.Workspace), b?.Path, ops.IsAvailable));
        // Task 840: the free detection (reads only) and the one-step setup, which needs an explicit confirm.
        project.MapGet("/checklist/detect", (string key, ProjectScopes p, CancellationToken ct) => OnboardingOperations.DetectAsync(p.Get(key), ct));
        project.MapPost("/checklist/setup", (string key, RepoSetupBody? b, ProjectScopes p, OnboardingOperations o, CancellationToken ct) =>
            o.SetUpAsync(p.Get(key), b, ct));
        // The auto setup (ADR 0105): analyze again, undo what it changed, or close its summary. Each answers with the checklist.
        project.MapPost("/auto-setup", async (string key, ProjectScopes p, WebUiOptions o, OnboardingOperations ops, CancellationToken ct) =>
        {
            p.Get(key);
            await ProjectAutoSetupRunner.RunAsync(new ProjectRegistry(o.Workspace), key, ct).ConfigureAwait(false);
            return ProjectChecklist.Build(p.Get(key), ops.IsAvailable);
        });
        project.MapPost("/auto-setup/undo", (string key, ProjectScopes p, WebUiOptions o, OnboardingOperations ops) =>
        {
            p.Get(key);
            ProjectAutoSetupRunner.Undo(new ProjectRegistry(o.Workspace), key);
            return ProjectChecklist.Build(p.Get(key), ops.IsAvailable);
        });
        project.MapPost("/auto-setup/ok", (string key, ProjectScopes p, WebUiOptions o, OnboardingOperations ops) =>
        {
            p.Get(key);
            ProjectAutoSetupRunner.Acknowledge(new ProjectRegistry(o.Workspace), key);
            return ProjectChecklist.Build(p.Get(key), ops.IsAvailable);
        });
    }

    private static void MapSetup(RouteGroupBuilder project)
    {
        project.MapGet("/setup", (string key, ProjectScopes p, SetupService s) => s.Load(p.Get(key)));
        project.MapGet("/planned-settings", () => Autopilot.Core.Config.PlannedSettings.Paths);
        project.MapPut("/setup", (string key, ProjectDraft draft, ProjectScopes p, SetupService s) => s.Save(p.Get(key), draft with { Key = key }));
        // The servers of the project's .mcp.json for the "MCP servers" section, and the listed ones it does not have (ADR 0174).
        project.MapGet("/mcp-servers", (string key, ProjectScopes p) => McpServersView.Build(p.Get(key)));
        project.MapGet("/pipelines", (string key, ProjectScopes p, SetupService s) => PipelineChoices.Build(s.Load(p.Get(key)).Pipeline));
        project.MapPost("/setup/models", (string key, ProjectDraft draft, ProjectScopes p, SetupService s) =>
            s.EffectiveModels(draft with { Key = p.Get(key).Project.Key }));
    }

    private static void MapModels(RouteGroupBuilder project)
    {
        // ----- model and effort: values from ModelResolver, with their sources -----
        project.MapGet("/models", (string key, ProjectScopes p, ModelOperations m) => m.Project(p.Get(key)));
        project.MapPut("/models", (string key, ModelChangeBody b, ProjectScopes p, ModelOperations m) => m.SaveProject(p.Get(key), b));
        project.MapGet("/pool/models", (string key, ProjectScopes p, ModelOperations m) => m.Pool(p.Get(key)));
        project.MapPut("/pool/models", (string key, ModelChangeBody b, ProjectScopes p, ModelOperations m) => m.SavePool(p.Get(key), b));
        // Task 623: the open tasks whose work is already in main (a preview), and the close of them.
        project.MapGet("/tasks/merged", (string key, ProjectScopes p, MergedTaskOperations m, CancellationToken ct) => m.PreviewAsync(p.Get(key), ct));
        project.MapPost("/tasks/close-merged", async (string key, ProjectScopes p, MergedTaskOperations m, CancellationToken ct) => new { closed = await m.CloseAsync(p.Get(key), ct).ConfigureAwait(false) });
        project.MapGet("/tasks/{number:int}/models", (string key, int number, ProjectScopes p, ModelOperations m) => m.ForTask(p.Get(key), number));
        project.MapPut("/tasks/{number:int}/models", (string key, int number, ModelChangeBody b, ProjectScopes p, ModelOperations m) => m.SaveTask(p.Get(key), number, b));
    }

    private static void MapInsights(RouteGroupBuilder project)
    {
        project.MapGet("/insights", async (string key, ProjectScopes p, CancellationToken ct, string? release, string? weeks) =>
        {
            var scope = p.Get(key);
            var inRelease = await QualityInsights.InReleaseAsync(scope, release, ct).ConfigureAwait(false);
            var steps = scope.AgentRuns.All().Where(r => inRelease?.Invoke(r.TaskId) ?? true);
            var now = scope.Options.Clock.GetUtcNow();
            var shown = int.TryParse(weeks, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n is 4 or 8 or 12 ? n : 4;
            return Autopilot.Core.Runs.UsageInsights.Build(steps) with
            {
                Quality = QualityInsights.For(scope, now, inRelease),
                Funnel = await QualityInsights.FunnelForAsync(scope, now, shown, inRelease, ct).ConfigureAwait(false),
            };
        });
        project.MapGet("/notifications", (string key, ProjectScopes p, NotificationOperations n) => n.Get(p.Get(key)));
        project.MapPut("/notifications", (string key, WebhookChangeBody b, ProjectScopes p, NotificationOperations n) => n.Save(p.Get(key), b));
    }

    private static void MapIntake(RouteGroupBuilder project)
    {
        project.MapGet("/intake-github", (string key, ProjectScopes p, IntakeOperations i) => i.Get(p.Get(key)));
        project.MapPut("/intake-github", (string key, IntakeChangeBody b, ProjectScopes p, IntakeOperations i, CancellationToken ct) => i.SaveAsync(p.Get(key), b, ct));
        project.MapPost("/intake-github/check", (string key, ProjectScopes p, IntakeOperations i, CancellationToken ct) => i.CheckNowAsync(p.Get(key), ct));
        project.MapGet("/publisher/status", (string key, ProjectScopes p, GitHubPublisherOperations o, CancellationToken ct) => o.StatusAsync(p.Get(key), ct));
        project.MapPost("/publisher/github-check", (string key, ProjectScopes p, GitHubPublisherOperations o, CancellationToken ct) => o.CheckAsync(p.Get(key), ct));
        project.MapGet("/intake-http", (string key, ProjectScopes p, HttpIntakeOperations i) => i.Get(p.Get(key)));
        project.MapPut("/intake-http", (string key, HttpIntakeChangeBody b, ProjectScopes p, HttpIntakeOperations i, CancellationToken ct) => i.SaveAsync(p.Get(key), b, ct));
        project.MapPost("/intake-http/check", (string key, ProjectScopes p, HttpIntakeOperations i, CancellationToken ct) => i.CheckNowAsync(p.Get(key), ct));
        project.MapGet("/intake-ado", (string key, ProjectScopes p, AdoIntakeOperations i) => i.Get(p.Get(key)));
        project.MapPut("/intake-ado", (string key, AdoIntakeChangeBody b, ProjectScopes p, AdoIntakeOperations i, CancellationToken ct) => i.SaveAsync(p.Get(key), b, ct));
        project.MapPost("/intake-ado/check", (string key, ProjectScopes p, AdoIntakeOperations i, CancellationToken ct) => i.CheckNowAsync(p.Get(key), ct));
        project.MapGet("/repo-assets",(string key, ProjectScopes p) => SetupService.RepoAssetsOf(p.Get(key).Project.RepositoryFolder));
        project.MapPost("/setup/naming-check", (string key, ProjectDraft draft, ProjectScopes p, SetupService s, CancellationToken ct) =>
            s.NamingCheckAsync(p.Get(key), draft with { Key = key }, ct));
        project.MapPost("/setup/check",(string key, StepBody b, ProjectScopes p, SetupService s, CancellationToken ct) =>
            s.CheckAsync(b.Step, b.Draft with { Key = key, RepositoryFolder = p.Get(key).Project.RepositoryFolder }, ct, b.Force));
    }

    private static void MapOnboarding(RouteGroupBuilder api, RouteGroupBuilder project)
    {
        // ----- onboarding analysis: estimate, start (only with an explicit confirm; runs in the background) and state -----
        api.MapGet("/onboarding/estimate", () => OnboardingOperations.Estimate());
        project.MapGet("/onboarding/estimate", (string key, ProjectScopes p) =>
        {
            p.Get(key);
            return OnboardingOperations.Estimate();
        });
        project.MapGet("/onboarding/state", (string key, ProjectScopes p, OnboardingOperations o) => o.State(p.Get(key)));
        project.MapPost("/onboarding/start", (string key, OnboardingStartBody? b, ProjectScopes p, OnboardingOperations o) =>
        {
            var state = o.Start(p.Get(key), b);
            return state.State == OnboardingOperations.Running
                ? Results.Accepted($"/api/projects/{key}/onboarding/state", state)
                : Results.Ok(state);
        });

        project.MapPost("/azure-devops/import", (string key, ImportBody b, ProjectScopes p, SetupService s, CancellationToken ct) =>
            s.ImportAsync(p.Get(key), b.DryRun, b.Limit, b.Release, ct));

        // ----- images of task descriptions -----
        project.MapPost("/attachments", (string key, HttpRequest request, ProjectScopes p, TaskOperations t, CancellationToken ct) =>
            AttachmentEndpoints.UploadAsync(p.Get(key), request, t, ct));
        project.MapGet("/attachments/{name}", (string key, string name, HttpContext context, ProjectScopes p) =>
            AttachmentEndpoints.Serve(p.Get(key), name, context));

        project.MapGet("/tracker-image", (string key, string? url, HttpContext context, ProjectScopes p, CancellationToken ct) =>
            TrackerImageEndpoint.ServeAsync(p.Get(key), url, context, ct));
    }
}
