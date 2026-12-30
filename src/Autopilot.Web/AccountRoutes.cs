using Autopilot.Core.Onboarding;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>The routes of the workspace itself: state, overview, Autopilot mode, sign-ins, updates and feedback.</summary>
internal static class AccountRoutes
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/state", (WebUiOptions o) =>
        {
            var projects = new ProjectRegistry(o.Workspace).List();
            return new { version = WebUi.Version, build = EmbeddedSite.BuildId, workspace = o.Workspace.Root, azureDevOps = o.AzureDevOps is not null, projects = projects.Select(Endpoints.SummaryWith(o)) };
        });

        // ----- the home page: one card per project in one read -----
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
        api.MapGet("/claude/usage-limit", (SignInOperations o) => o.UsageLimit());
        api.MapPut("/claude/usage-limit", (UsageLimitBody b, SignInOperations o) => o.SetUsageLimit(b.Percent));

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
    }
}
