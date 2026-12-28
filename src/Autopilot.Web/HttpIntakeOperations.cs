using System.Text.Json.Nodes;
using Autopilot.Core.Config;
using Autopilot.Core.Intake;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>Change of <c>intake.http</c>. A null part is left as it is. There is no token field: the token is only ever read from the variable <see cref="TokenEnvVar"/> names.</summary>
public sealed record HttpIntakeChangeBody(bool? Enabled, string? Url, string? Project, string? Runner, string? TokenEnvVar, int? IntervalSeconds, int? LeaseSeconds, string? AutoQueue);

/// <summary>
/// What the Settings page shows of the HTTP task source (ADR 0261): the settings, the last check, the tasks taken and the claims held.
/// <see cref="TokenEnvVar"/> is the name of the variable; the token itself is in no view.
/// </summary>
public sealed record HttpIntakeView(
    bool Enabled,
    string? Url,
    string? Project,
    string? Runner,
    string? TokenEnvVar,
    bool TokenAvailable,
    int IntervalSeconds,
    int LeaseSeconds,
    string AutoQueue,
    IReadOnlyList<string> AutoQueueChoices,
    IntakeLastCheck? Last,
    int Taken,
    int ClaimsHeld);

/// <summary>Reads and writes <c>intake.http</c> and runs one check on request ("Check now"): the same import the pool loop runs.</summary>
public sealed class HttpIntakeOperations(ScheduleOperations schedules, Func<HttpIntakeConfig, HttpTaskSourceClient>? clients = null)
{
    private static readonly string Prefix = HttpIntakeAutomation.ExternalId(string.Empty);

    public HttpIntakeView Get(ProjectScope scope)
    {
        var http = HttpIntakeAutomation.ConfigOf(scope.Settings.Read().Config.Intake);
        var tasks = scope.LocalTasks;
        var last = tasks?.LastIntake();
        var taken = tasks?.CountByExternalPrefix(Prefix) ?? 0;
        var held = tasks?.List().Count(t => t.ExternalId is not null && t.ExternalId.StartsWith(Prefix, StringComparison.Ordinal)) ?? 0;
        var tokenName = http.TokenEnvVar?.Trim();
        return new HttpIntakeView(http.Enabled, http.Url, http.Project, http.Runner, http.TokenEnvVar,
            HttpIntakeConfig.IsTokenEnvVar(tokenName) && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(tokenName!)),
            http.IntervalSeconds, http.LeaseSeconds, http.EffectiveAutoQueue, IntakeAutoQueue.All,
            last is { } l ? new IntakeLastCheck(l.At, l.Note) : null, taken, held);
    }

    public async Task<HttpIntakeView> SaveAsync(ProjectScope scope, HttpIntakeChangeBody body, CancellationToken ct)
    {
        var change = new JsonObject();
        if (body.Enabled is { } enabled) { change["enabled"] = enabled; }
        if (body.Url is not null) { change["url"] = Text(body.Url); }
        if (body.Project is not null) { change["project"] = Text(body.Project); }
        if (body.Runner is not null) { change["runner"] = Text(body.Runner); }
        if (body.TokenEnvVar is not null) { change["tokenEnvVar"] = Text(body.TokenEnvVar); }
        if (body.IntervalSeconds is { } interval) { change["intervalSeconds"] = interval; }
        if (body.LeaseSeconds is { } lease) { change["leaseSeconds"] = lease; }
        if (body.AutoQueue is { } autoQueue) { change["autoQueue"] = autoQueue; }
        if (change.Count > 0)
        {
            scope.Settings.Save(new JsonObject { ["intake"] = new JsonObject { ["http"] = change } });
        }

        // ADR 0261: the triage reason and the final comment are written by the source write-back automation, so its schedule follows the intake.
        var saved = scope.Settings.Read().Config.Intake.Http;
        await schedules.SyncHttpIntakeAsync(scope, saved.IsComplete, saved.IntervalSeconds, ct).ConfigureAwait(false);
        await schedules.SyncSourceWriteBackAsync(scope, HttpIntakeAutomation.EffectiveWriteBack(scope.Settings.Read().Config).Enabled, ct).ConfigureAwait(false);
        return Get(scope);
    }

    private static JsonNode? Text(string value) => string.IsNullOrWhiteSpace(value) ? null : JsonValue.Create(value.Trim());

    /// <summary>"Check now": imports the ready tasks of the source once, in this process, and reports it as the last check. Refused while the intake is off or incomplete.</summary>
    public async Task<HttpIntakeView> CheckNowAsync(ProjectScope scope, CancellationToken ct)
    {
        var http = HttpIntakeAutomation.ConfigOf(scope.Settings.Read().Config.Intake);
        if (!http.Enabled)
        {
            throw new WorkspaceException("The HTTP task source intake is off. Switch it on first.");
        }

        if (!http.IsComplete)
        {
            throw new WorkspaceException("The HTTP task source intake needs url, project, runner and tokenEnvVar.");
        }

        var tasks = scope.LocalTasks ?? throw new WorkspaceException("This project keeps its tasks in a tracker, so the HTTP task source does not apply.");
        var report = await new HttpIntakeAutomation(tasks, (clients ?? HttpTaskSourceClient.Create)(http)).RunAsync(http, ct).ConfigureAwait(false);
        var state = new Autopilot.Core.Pool.PoolStateStore(scope.Workspace, scope.Project.Key);
        if (HttpIntakeAutomation.LeaseNote(http, report) is { } note
            && !state.IsRunAlive(scope.Options.Clock.GetUtcNow(), Autopilot.Core.Pool.PoolStateStore.DefaultStaleAfter, Autopilot.Core.Pool.ProjectRunLock.IsAlive, Environment.ProcessId))
        {
            tasks.MarkIntake(scope.Options.Clock.GetUtcNow(), report.Summary + " " + note);
        }
        return Get(scope);
    }
}
