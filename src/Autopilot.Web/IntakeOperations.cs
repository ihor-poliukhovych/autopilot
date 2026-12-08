using System.Text.Json.Nodes;
using Autopilot.Core.Config;
using Autopilot.Core.Intake;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Settings;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>Change of <c>intake.github</c>. A null part is left as it is.</summary>
public sealed record IntakeChangeBody(bool? Enabled, string? Repository, IReadOnlyList<string>? Labels, int? IntervalMinutes, bool? CloseOnMerge = null, string? AutoQueue = null);

/// <summary>The last check: when, and what it did in one sentence.</summary>
public sealed record IntakeLastCheck(DateTimeOffset At, string Note);

/// <summary>What the Settings page shows of the GitHub issue intake.</summary>
public sealed record IntakeView(bool Enabled, string? Repository, IReadOnlyList<string> Labels, int IntervalMinutes, IReadOnlyList<int> IntervalChoices, IntakeLastCheck? Last, int Imported, string ReadsWith, bool CloseOnMerge, string AutoQueue, IReadOnlyList<string> AutoQueueChoices);

/// <summary>Reads and writes <c>intake.github</c> and runs one check on request. GitHub is only read.</summary>
public sealed class IntakeOperations(ScheduleOperations schedules)
{
    public static readonly IReadOnlyList<int> Choices = [15, 30, 60];

    public IntakeView Get(ProjectScope scope)
    {
        var github = scope.Settings.Read().Config.Intake.Github;
        var tasks = scope.LocalTasks;
        var last = tasks?.LastIntake();
        var imported = tasks is not null && GithubIntakeConfig.IsRepository(github.Repository)
            ? tasks.CountByExternalPrefix(GitHubIntakeService.ExternalIdPrefix(github.Repository!)) : 0;
        return new IntakeView(github.Enabled, github.Repository, [.. github.Labels], github.IntervalMinutes, Choices,
            last is { } l ? new IntakeLastCheck(l.At, l.Note) : null, imported, "the gh CLI you are signed in with (no token stored)", github.CloseOnMerge, github.EffectiveAutoQueue, IntakeAutoQueue.All);
    }

    public async Task<IntakeView> SaveAsync(ProjectScope scope, IntakeChangeBody body, CancellationToken ct)
    {
        var change = new JsonObject();
        if (body.Enabled is { } enabled) { change["enabled"] = enabled; }
        if (body.Repository is not null) { change["repository"] = string.IsNullOrWhiteSpace(body.Repository) ? null : JsonValue.Create(body.Repository.Trim()); }
        if (body.Labels is not null) { change["labels"] = new JsonArray([.. body.Labels.Select(l => (JsonNode?)JsonValue.Create((l ?? "").Trim())).Where(n => n is not null && n.GetValue<string>().Length > 0)]); }
        if (body.IntervalMinutes is { } interval) { change["intervalMinutes"] = interval; }
        if (body.CloseOnMerge is { } closeOnMerge) { change["closeOnMerge"] = closeOnMerge; }
        if (body.AutoQueue is { } autoQueue) { change["autoQueue"] = autoQueue; }
        if (change.Count > 0)
        {
            scope.Settings.Save(new JsonObject { ["intake"] = new JsonObject { ["github"] = change } });
        }

        var saved = scope.Settings.Read().Config.Intake.Github;
        await schedules.SyncGithubIntakeAsync(scope, saved.Enabled, saved.IntervalMinutes, ct).ConfigureAwait(false);
        return Get(scope);
    }

    /// <summary>
    /// "Check now": runs the same automation once, in the background (<c>schedule run github-intake</c>): import, triage and the
    /// pool decision. Refused while it is off or while a run is going.
    /// </summary>
    public async Task<IntakeView> CheckNowAsync(ProjectScope scope, CancellationToken ct)
    {
        var github = scope.Settings.Read().Config.Intake.Github;
        if (!github.Enabled)
        {
            throw new WorkspaceException("The GitHub intake is off. Switch it on first.");
        }

        _ = scope.LocalTasks ?? throw new WorkspaceException("This project keeps its tasks in a tracker, so the GitHub intake does not apply.");
        await schedules.SyncGithubIntakeAsync(scope, true, github.IntervalMinutes, ct).ConfigureAwait(false);
        schedules.Run(scope, ScheduleKinds.GithubIntakeId);
        return Get(scope);
    }
}
