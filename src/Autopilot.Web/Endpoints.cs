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

/// <summary>The body of "verified on dev / prod" (task 852): <c>stage</c> is "dev" or "prod".</summary>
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
/// Every route of the UI. Each handler calls one service method and returns its result; the rules live in
/// the services and in the core library.
/// </summary>
internal static class Endpoints
{
    public static void Map(WebApplication app)
    {
        ProjectScope.Logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Autopilot.Web.Tracker");
        KbUpdateFlow.Logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Autopilot.Web.Knowledge");
        var api = app.MapGroup("/api");

        api.MapGet("/state", (WebUiOptions o) =>
        {
            var projects = new ProjectRegistry(o.Workspace).List();
            return new { version = WebUi.Version, build = EmbeddedSite.BuildId, workspace = o.Workspace.Root, azureDevOps = o.AzureDevOps is not null, projects = projects.Select(SummaryWith(o)) };
        });

        // ----- the home page: one card per project in one read (task 1221) -----
        api.MapGet("/overview", (OverviewOperations o, CancellationToken ct) => o.GetAsync(ct));

        // ----- Autopilot mode: one switch for the whole workspace (the site header) -----
        api.MapGet("/autopilot-mode", (AutopilotModeOperations o) => o.Get());
        api.MapPut("/autopilot-mode", (AutopilotModeBody b, AutopilotModeOperations o) => o.Set(b));

        // ----- Claude Code sign-in of this computer: the account every agent run uses -----
        api.MapGet("/claude/account", (WebUiOptions o, CancellationToken ct) =>
            o.ClaudeAccount?.StatusAsync(ct) ?? Task.FromResult(ClaudeAccountView.NotAvailable));
        api.MapPost("/claude/login", (WebUiOptions o) =>
            o.ClaudeAccount?.StartLogin() ?? new ClaudeLoginStart(false, "claude auth login", ClaudeAccountView.NotAvailable.Problem));

        // ----- the sign-ins of the workspace (ADR 0074): list, add (own config folder), sign in again, check, remove -----
        api.MapGet("/claude/sign-ins", (SignInOperations o) => o.List());
        api.MapPost("/claude/sign-ins", (AddSignInBody? b, SignInOperations o) => o.Add(b?.Name));
        api.MapPost("/claude/sign-ins/{name}/login", (string name, SignInOperations o) => o.Login(name));
        api.MapPost("/claude/sign-ins/{name}/check", (string name, SignInOperations o, CancellationToken ct) => o.CheckAsync(name, ct));
        api.MapDelete("/claude/sign-ins/{name}", (string name, SignInOperations o) => o.Remove(name));

        // ----- the pools paused because of the account, for the banner in the site header -----
        api.MapGet("/pauses", (WebUiOptions o, ProjectScopes p, CancellationToken ct) => AccountPauses.ListAsync(o, p, ct));

        // ----- Update button: the version, the daily check of the latest release tag, and the update itself -----
        api.MapGet("/update", (UpdateOperations o, CancellationToken ct) => o.StatusAsync(false, ct));
        api.MapPost("/update/check", (UpdateOperations o, CancellationToken ct) => o.StatusAsync(true, ct));
        api.MapPut("/update/settings", (UpdateSettingsBody b, UpdateOperations o) => o.SaveSettings(b));
        api.MapPost("/update/start", (UpdateStartBody b, UpdateOperations o) => Results.Accepted(null, o.Start(b.Force is true, b.Mode)));
        api.MapPost("/update/cancel", (UpdateOperations o) => new { cancelled = o.Cancel() });
        api.MapGet("/update/progress", (UpdateOperations o) => o.Progress());

        // ----- feedback: builds the prefilled GitHub new-issue address; nothing is sent from here -----
        api.MapPost("/feedback", (FeedbackBody b) => Feedback.Build(b, WebUi.Version, Feedback.OperatingSystem, Feedback.LocalNames()));
        // Error-report mode: the preview only redacts; the confirm redacts again and hands the text to IErrorReportSink.
        api.MapPost("/feedback/error-report/preview", (ErrorReportPreviewBody b) => ErrorReport.Preview(b));
        api.MapPost("/feedback/error-report/confirm", (ErrorReportConfirmBody b, IErrorReportSink sink, CancellationToken ct) => ErrorReport.ConfirmAsync(b, sink, ct));

        // ----- projects and the wizard -----
        api.MapGet("/projects", (WebUiOptions o) => new ProjectRegistry(o.Workspace).List().Select(Summary));
        api.MapPost("/wizard/defaults", (FolderBody b, SetupService s, CancellationToken ct) => s.DefaultsAsync(b.Folder ?? string.Empty, b.BaseBranch, ct));
        api.MapPost("/wizard/analyze", (FolderBody b, SetupService s, CancellationToken ct) => s.AnalyzeAsync(b.Folder ?? string.Empty, ct));
        api.MapPost("/wizard/proposal", (FolderBody b, SetupService s, CancellationToken ct) => s.ProposalAsync(b.Folder ?? string.Empty, ct));
        api.MapPost("/wizard/naming", (NamingBody b) => SetupService.NamingPreviewOf(b));
        api.MapPost("/wizard/repo-assets", (FolderBody b) => SetupService.RepoAssetsOf(b.Folder ?? string.Empty));
        api.MapPost("/wizard/style-facts", (FolderBody b) => SetupService.StyleFactsOf(b.Folder ?? string.Empty));
        api.MapPost("/wizard/check",(StepBody b, SetupService s, CancellationToken ct) => s.CheckAsync(b.Step, b.Draft, ct, b.Force));
        // Task 645: add a project from a git URL: the proposed parent folder, the clone (a background job) and its state.
        api.MapGet("/wizard/clone-defaults", (CloneJobs c) => new { parent = c.ProposedParent() });
        api.MapPost("/wizard/clone", (CloneBody b, CloneJobs c) => c.Start(b.Url, b.Parent));
        api.MapGet("/wizard/clone/{id}", (string id, CloneJobs c) => c.Get(id) is { } view ? Results.Ok(view) : Results.NotFound(new { error = "There is no such clone." }));
        api.MapPost("/wizard/models", (ProjectDraft draft, SetupService s) => s.EffectiveModels(draft));
        api.MapGet("/pipelines", () => PipelineChoices.Build(null));
        // The step names, their order and the old names that read as them: the one list the scripts use (task 635, ADR 0095).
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
            }

            return Results.Created($"/api/projects/{draft.Key}", created);
        });

        var project = api.MapGroup("/projects/{key}");
        project.MapGet("/", (string key, ProjectScopes p) => Summary(p.Get(key).Project));
        // Renames only the display name (the key, which names folders, never changes).
        project.MapPut("/name", (string key, NameBody b, ProjectScopes p, WebUiOptions o) =>
        {
            var name = (b.DisplayName ?? string.Empty).Trim();
            if (name.Length == 0 || name.Length > 80)
            {
                throw new Autopilot.Core.Workspace.WorkspaceException("The project name must be 1 to 80 characters.");
            }

            p.Get(key);
            return Summary(new ProjectRegistry(o.Workspace).Update(key, new ProjectUpdate(DisplayName: name)));
        });
        // Task 644: the setup warning of a project added without a passing build and test, and its turn-off.
        project.MapGet("/setup-warning", (string key, ProjectScopes p, WebUiOptions o) => SetupWarningOf(o, p.Get(key).Project));
        project.MapPost("/setup-warning/off", (string key, ProjectScopes p, WebUiOptions o) =>
        {
            p.Get(key);
            return SetupWarningOf(o, SetupWarning.TurnOff(new ProjectRegistry(o.Workspace), key));
        });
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
        project.MapGet("/setup", (string key, ProjectScopes p, SetupService s) => s.Load(p.Get(key)));
        project.MapGet("/planned-settings", () => Autopilot.Core.Config.PlannedSettings.Paths);
        project.MapPut("/setup", (string key, ProjectDraft draft, ProjectScopes p, SetupService s) => s.Save(p.Get(key), draft with { Key = key }));
        // The servers of the project's .mcp.json for the "MCP servers" section, and the listed ones it does not have (ADR 0174).
        project.MapGet("/mcp-servers", (string key, ProjectScopes p) => McpServersView.Build(p.Get(key)));
        project.MapGet("/pipelines", (string key, ProjectScopes p, SetupService s) => PipelineChoices.Build(s.Load(p.Get(key)).Pipeline));
        project.MapPost("/setup/models", (string key, ProjectDraft draft, ProjectScopes p, SetupService s) =>
            s.EffectiveModels(draft with { Key = p.Get(key).Project.Key }));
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
        project.MapGet("/insights", async (string key, ProjectScopes p, CancellationToken ct, string? release, string? weeks) =>
        {
            var scope = p.Get(key);
            var inRelease = await QualityInsights.InReleaseAsync(scope, release, ct).ConfigureAwait(false);
            var steps = scope.AgentRuns.All().Where(r => inRelease?.Invoke(r.TaskId) ?? true);
            var now = DateTimeOffset.UtcNow;
            var shown = int.TryParse(weeks, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n is 4 or 8 or 12 ? n : 4;
            return Autopilot.Core.Runs.UsageInsights.Build(steps) with
            {
                Quality = QualityInsights.For(scope, now, inRelease),
                Funnel = await QualityInsights.FunnelForAsync(scope, now, shown, inRelease, ct).ConfigureAwait(false),
            };
        });
        project.MapGet("/notifications", (string key, ProjectScopes p, NotificationOperations n) => n.Get(p.Get(key)));
        project.MapPut("/notifications", (string key, WebhookChangeBody b, ProjectScopes p, NotificationOperations n) => n.Save(p.Get(key), b));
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

        // ----- tasks -----
        var tasks = project.MapGroup("/tasks");
        tasks.MapGet("/", (string key, string? state, string? q, int? page, int? pageSize, string? release, ProjectScopes p, TaskOperations t, CancellationToken ct) =>
            t.ListAsync(p.Get(key), ct, new TaskQuery(state, q, page ?? 1, pageSize, release)));
        tasks.MapPost("/", (string key, TaskBody b, ProjectScopes p, TaskOperations t, CancellationToken ct) =>
            t.AddAsync(p.Get(key), b.Title ?? string.Empty, b.Body, b.Labels, ct));
        tasks.MapGet("/tree", (string key, string? release, ProjectScopes p, TaskOperations t, CancellationToken ct) => t.TreeAsync(p.Get(key), ct, release));
        tasks.MapGet("/grouping", (string key, ProjectScopes p, TaskOperations t) => t.GroupPreview(p.Get(key)));
        tasks.MapPost("/grouping", (string key, GroupingBody b, ProjectScopes p, TaskOperations t) => t.GroupApply(p.Get(key), b.Groups ?? []));
        tasks.MapPost("/grouping/undo", (string key, ProjectScopes p, TaskOperations t) => t.GroupUndo(p.Get(key)));
        tasks.MapPost("/{number:int}/parent", (string key, int number, ParentBody b, ProjectScopes p, TaskOperations t) =>
            t.SetParent(p.Get(key), number, b.ParentId));
        tasks.MapGet("/{number:int}", (string key, int number, ProjectScopes p, TaskOperations t, CancellationToken ct) => t.DetailAsync(p.Get(key), number, ct));
        tasks.MapPut("/{number:int}", async (string key, int number, TaskBody b, ProjectScopes p, TaskOperations t, CancellationToken ct) =>
        {
            try
            {
                t.Save(p.Get(key), number, b);
            }
            catch (Autopilot.Core.Tasks.TaskVersionConflictException e)
            {
                var reason = $"The task changed since you loaded it: {e.Message}.";
                return Results.Json(new { error = reason, problems = new[] { reason }, version = e.CurrentVersion, reason = e.Message }, statusCode: 409);
            }

            return Results.Ok(await t.DetailAsync(p.Get(key), number, ct));
        });
        tasks.MapPost("/{number:int}/comments", (string key, int number, TextBody b, ProjectScopes p, TaskOperations t) =>
            t.Comment(p.Get(key), number, b.Text ?? string.Empty));
        tasks.MapPost("/{number:int}/close", async (string key, int number, ProjectScopes p, TaskOperations t, MergedTaskOperations m, CancellationToken ct) =>
        {
            var scope = p.Get(key);
            if (await m.CloseTaskAsync(scope, number, ct).ConfigureAwait(false) is not { } changed)
            {
                return new { changed = t.SetClosed(scope, number, true) };
            }

            // A closed task leaves the pool too, so its Inbox card does not come back (D-069).
            scope.Pool.Remove(number.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return new { changed };
        });
        tasks.MapPost("/{number:int}/reopen", (string key, int number, ProjectScopes p, TaskOperations t) => new { changed = t.SetClosed(p.Get(key), number, false) });
        tasks.MapGet("/{id}/card", (string key, string id, ProjectScopes p, TaskOperations t, CancellationToken ct) => t.CardAsync(p.Get(key), id, ct));
        tasks.MapGet("/{id}/steps", async (string key, string id, ProjectScopes p, TaskOperations t, CancellationToken ct) =>
        {
            var scope = p.Get(key);
            var poolState = new Autopilot.Core.Pool.PoolStateStore(scope.Workspace, scope.Project.Key);
            // A running slot a dead pool left behind is not running (#575, ADR 0202).
            var slot = TaskOperations.PoolAlive(scope, poolState)
                ? poolState.Slots().FirstOrDefault(s => s.WorkItemId == id && s.State == "running") : null;
            var runsLog = Autopilot.Core.Local.ProjectPaths.IsValidId(id)
                ? Path.Combine(Autopilot.Core.Local.ProjectPaths.RunFolder(scope.Project.RepositoryFolder, id, scope.DataFolder), "runs.jsonl")
                : null;
            var runFolder = Autopilot.Core.Local.ProjectPaths.IsValidId(id)
                ? Autopilot.Core.Local.ProjectPaths.RunFolder(scope.Project.RepositoryFolder, id, scope.DataFolder)
                : null;
            // The draft pull request of the task's last run and its status on the tracker (#495): read before the card, so a merge a
            // person made there is recorded and the card reads it. A tracker that cannot be read leaves the status unknown.
            var lastRun = scope.Runs.List(id, 1).FirstOrDefault();
            string? draftStatus = null;
            try
            {
                draftStatus = await DraftMerges.StatusAsync(scope, lastRun, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }

            // The card's dots lay over the chips; a tracker that cannot be read leaves the chips as they are.
            PipelineCard? card = null;
            try
            {
                card = await t.FindCardAsync(scope, id, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }

            // A local task that the deployed check labelled shows its Verify chips with the commit and time (ADR 0169); other tasks are unchanged.
            var detail = scope.Project.TaskSource == ProjectRegistry.LocalSource && int.TryParse(id, out var number)
                ? (scope.LocalTasks ?? new Autopilot.Core.Tasks.LocalTaskService(scope.Workspace, scope.Project.Key)).Show(number) : null;
            var deployed = detail is not null && detail.Task.Labels.Any(l => l.StartsWith(Autopilot.Core.Tasks.DeployedCheck.LabelPrefix, StringComparison.OrdinalIgnoreCase)) ? detail : null;
            var taskRun = TaskOperations.RunViews(scope, [id]).GetValueOrDefault(id);
            var steps = PipelineRunView.For(scope.AgentRuns, id, slot, runsLog, runFolder,
                new Autopilot.Core.Pool.PoolStateStore(scope.Workspace, scope.Project.Key).CurrentPause(),
                PipelineShape.Of(scope.Settings.Read().Config).ForTask(scope.AgentRuns.ForTask(id).Select(r => r.Role)),
                new Autopilot.Core.Pool.PoolRunEventStore(scope.Workspace, scope.Project.Key).TaskIds().Contains(id, StringComparer.Ordinal),
                scope.AgentRuns.ForTask(id).Any(r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Spec && !r.Skipped),
                deployed?.Task.Labels, deployed?.History,
                card?.Dots.FirstOrDefault(d => d.Id == Autopilot.Core.Pipeline.PipelineDisplaySteps.Verify)?.State == DotState.Current, taskRun) with
            {
                Questions = TaskQuestions.For(scope, id),
                Regressions = new Autopilot.Core.Runs.RegressionStore(scope.Workspace, scope.Project.Key).CountFor(id),
            };
            steps = steps with { Stages = PipelineLiveSteps.WithDraftPullRequest(steps.Stages, lastRun?.PullRequest, draftStatus, scope.Settings.Read().Config.Publisher.Draft) };
            if (lastRun is { Branch: { Length: > 0 } draftBranch } && Autopilot.Core.PullRequests.DraftPublishing.IsLocalDraft(lastRun))
            {
                steps = steps with { Stages = PipelineLiveSteps.WithLocalDraft(steps.Stages, draftBranch) };
            }

            steps = card is null ? steps : steps with { Stages = PipelineSteps.WithStoppedDots(PipelineSteps.WithDots(steps.Stages, card.Dots), card.Dots) };
            return steps with { Stages = t.WithVerifyFailures(scope, id, steps.Stages) };
        });
        tasks.MapPost("/{id}/check-again", async (string key, string id, VerifyBody b, ProjectScopes p, TaskOperations t, CancellationToken ct) =>
            await t.CheckAgainAsync(p.Get(key), id, b.Stage, ct).ConfigureAwait(false));
        tasks.MapPost("/{id}/verify", async (string key, string id, VerifyBody b, ProjectScopes p, TaskOperations t, CancellationToken ct) =>
            new { labels = await t.VerifyAsync(p.Get(key), id, b.Stage, ct).ConfigureAwait(false) });
        tasks.MapPost("/{id}/start", (string key, string id, TaskStartBody? b, ProjectScopes p, TaskOperations t) => t.Start(p.Get(key), id, b?.NoPublish is true));
        tasks.MapPost("/{id}/triage", (string key, string id, ProjectScopes p, TaskOperations t) =>
            Results.Accepted(null, t.StartTriage(p.Get(key), id)));
        tasks.MapPost("/{id}/investigate", (string key, string id, ProjectScopes p, TaskOperations t) =>
            Results.Accepted(null, t.StartInvestigate(p.Get(key), id)));
        tasks.MapPost("/{number:int}/answer", async (string key, int number, AnswerBody b, ProjectScopes p, TaskOperations t, CancellationToken ct) =>
        {
            await TaskOperations.ApplyLinkTrustAsync(p.Get(key), number, b.Option, b.Text, b.Host, ct);
            t.Answer(p.Get(key), number, b.Text ?? string.Empty);
            return await t.DetailAsync(p.Get(key), number, ct);
        });
        tasks.MapPost("/{number:int}/answer-and-continue", (string key, int number, AnswerBody b, ProjectScopes p, TaskOperations t, CancellationToken ct) =>
            t.AnswerAndContinueAsync(p.Get(key), number, b.Text ?? string.Empty, ct, b.Option, b.PostToTracker == true, b.Host));
        project.MapGet("/needs-human", (string key, ProjectScopes p, TaskOperations t, CancellationToken ct) => t.NeedsHumanAsync(p.Get(key), ct));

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

        // ----- knowledge base proposals -----
        var kb = project.MapGroup("/kb/proposals");
        kb.MapGet("/", (string key, ProjectScopes p, KbOperations k, CancellationToken ct) => k.PendingAsync(p.Get(key), ct));
        kb.MapPost("/{id:long}/accept", (string key, long id, ProjectScopes p, KbOperations k, CancellationToken ct) => k.AcceptAsync(p.Get(key), id, ct));
        kb.MapPost("/{id:long}/reject", (string key, long id, ProjectScopes p, KbOperations k) => k.Reject(p.Get(key), id));
        kb.MapPost("/{id:long}/refresh", (string key, long id, ProjectScopes p, KbOperations k, CancellationToken ct) => k.RefreshAsync(p.Get(key), id, ct));
        kb.MapGet("/{id:long}/edit", (string key, long id, ProjectScopes p, KbOperations k, CancellationToken ct) => k.EditAsync(p.Get(key), id, ct));
        kb.MapPost("/{id:long}/edit-accept", (string key, long id, EditAcceptBody b, ProjectScopes p, KbOperations k, CancellationToken ct) => k.EditAcceptAsync(p.Get(key), id, b.Text, b.Version, ct));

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
        // Task 1134 (ADR 0229): push the waiting local drafts with the current publisher. Only a click gets here; nothing publishes by itself.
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
            new { removed = await o.RemoveScheduleAsync(p.Get(key), ct).ConfigureAwait(false) });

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

        // ----- runs and jobs -----
        project.MapGet("/runs", (string key, ProjectScopes p, RunOperations r, CancellationToken ct) => r.OverviewAsync(p.Get(key), ct));
        project.MapGet("/runs/{id:long}", (string key, long id, ProjectScopes p, RunOperations r, CancellationToken ct) => r.DetailAsync(p.Get(key), id, ct));
        project.MapGet("/runs/{id:long}/diff", (string key, long id, string? scope, ProjectScopes p, RunOperations r, CancellationToken ct) => r.ScopedDiffAsync(p.Get(key), id, scope, ct));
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
        project.MapPost("/runs/{id:long}/decision", (string key, long id, DecisionBody b, ProjectScopes p, RunOperations r) =>
            new { recorded = r.Decide(p.Get(key), id, b.Decision ?? string.Empty) });
        project.MapGet("/jobs/{id}", (string key, string id, ProjectScopes p, RunOperations r, CancellationToken ct) => r.JobAsync(p.Get(key), id, ct));
        project.MapGet("/logs", (string key, string? path, int? kb, long? before, ProjectScopes p) =>
            LogFiles.Read(Path.Combine(p.Get(key).DataFolder, "out"), path, kb, before));
        project.MapGet("/logs/files", (string key, string? dir, ProjectScopes p) =>
            LogFiles.List(Path.Combine(p.Get(key).DataFolder, "out"), dir));
        project.MapPost("/jobs/{id}/stop", (string key, string id, ProjectScopes p, RunOperations r) => new { stopped = r.Stop(p.Get(key), id) });

        // ----- settings: the last deployed commit read per environment (ADR 0169) -----
        project.MapGet("/settings/deployed", (string key, ProjectScopes p) =>
        {
            var scope = p.Get(key);
            var reads = new Autopilot.Core.Tasks.DeployedReadStore(Path.Combine(scope.Workspace.ProjectFolder(scope.Project.Key), "deployed-commits.json")).List();
            var verify = scope.Settings.Read().Config.Verify;
            // One row per configured environment (a command is set and the environment is verified), with the last read if there is one.
            return (verify.DeployedCommitCommand ?? new Dictionary<string, IReadOnlyList<string>>())
                .Where(c => c.Value is { Count: > 0 } && verify.Checks(c.Key.Trim()))
                .Select(c => c.Key.Trim().ToLowerInvariant()).Distinct().OrderBy(e => e, StringComparer.Ordinal)
                .Select(env =>
                {
                    var read = reads.FirstOrDefault(r => string.Equals(r.Environment, env, StringComparison.OrdinalIgnoreCase));
                    return new { environment = env, commit = read?.Commit, shortCommit = read is null ? null : read.Commit[..Math.Min(7, read.Commit.Length)], readAt = read?.ReadAt };
                }).ToList();
        });

        // ----- settings: the sites a person trusts for links in tasks (ADR 0275). Only a person writes this list: here and in the Inbox answer. -----
        project.MapGet("/settings/trusted-sites", (string key, ProjectScopes p) =>
            new Autopilot.Core.Net.TrustedSiteStore(p.Get(key).Workspace, key).List());
        project.MapPost("/settings/trusted-sites", (string key, TrustedSiteBody b, ProjectScopes p) =>
        {
            var sites = new Autopilot.Core.Net.TrustedSiteStore(p.Get(key).Workspace, key);
            return sites.Add(b.Host ?? string.Empty) ? sites.List() : throw new ArgumentException("Give a host name such as example.com, without https:// or a path.");
        });
        project.MapDelete("/settings/trusted-sites/{host}", (string key, string host, ProjectScopes p) =>
        {
            var sites = new Autopilot.Core.Net.TrustedSiteStore(p.Get(key).Workspace, key);
            sites.Remove(host);
            return sites.List();
        });

        // ----- settings: the git history of the settings file (read only; restoring is 'autopilot workspace restore') -----
        project.MapGet("/settings/history", (string key, int? limit, ProjectScopes p) =>
        {
            var scope = p.Get(key);
            var history = new WorkspaceHistory(scope.Workspace.Root);
            var status = history.Status();
            var commits = history.List(scope.Project.Key, Math.Clamp(limit ?? 20, 1, 100));
            return new
            {
                versioned = status.Versioned,
                reason = status.Reason,
                commits = commits.Select(c => new { c.Hash, c.ShortHash, time = c.When, c.Message, diff = history.DiffOfCommit(c.Hash, scope.Project.Key) }),
            };
        });

        // ----- settings: context documents -----
        project.MapGet("/context", (string key, ProjectScopes p) => p.Get(key).Settings.ListContextFiles());
        project.MapGet("/context/file", (string key, string path, ProjectScopes p) =>
            new { path, text = p.Get(key).Settings.ReadContext(path) ?? string.Empty, exists = p.Get(key).Settings.ReadContext(path) is not null });
        project.MapPut("/context/file", (string key, ContextFileBody b, ProjectScopes p) =>
        {
            p.Get(key).Settings.WriteContext(b.Path ?? string.Empty, b.Text ?? string.Empty);
            return new { saved = true };
        });
    }

    private static Func<ProjectRecord, object> SummaryWith(WebUiOptions o) => p => new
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

    private static object SetupWarningOf(WebUiOptions o, ProjectRecord project) => new
    {
        on = SetupWarning.ActiveTask(o.Workspace, project) is not null,
        task = SetupWarning.ActiveTask(o.Workspace, project),
    };

    private static object Summary(ProjectRecord p) => new
    {
        p.Key,
        p.DisplayName,
        p.RepositoryFolder,
        p.BaseBranch,
        p.TaskSource,
        p.CreatedAt,
    };
}
