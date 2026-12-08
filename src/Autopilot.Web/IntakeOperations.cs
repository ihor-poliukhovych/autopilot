using System.Text.Json.Nodes;
using Autopilot.Core.Config;
using Autopilot.Core.Intake;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Settings;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>Change of <c>intake.github</c>. A null part is left as it is.</summary>
public sealed record IntakeChangeBody(bool? Enabled, string? Repository, IReadOnlyList<string>? Labels, int? IntervalMinutes, bool? CloseOnMerge = null, string? AutoQueue = null, string? WriteBack = null);

/// <summary>The last check: when, and what it did in one sentence.</summary>
public sealed record IntakeLastCheck(DateTimeOffset At, string Note);

/// <summary>What the Settings page shows of the GitHub issue intake.</summary>
public sealed record IntakeView(bool Enabled, string? Repository, IReadOnlyList<string> Labels, int IntervalMinutes, IReadOnlyList<int> IntervalChoices, IntakeLastCheck? Last, int Imported, string ReadsWith, bool CloseOnMerge, string AutoQueue, IReadOnlyList<string> AutoQueueChoices, IntakeWriteBackView WriteBack);

/// <summary>The last run of the write-back automation: when, how it ended, and its report.</summary>
public sealed record WriteBackLastRun(DateTimeOffset At, string State, string Summary);

/// <summary>
/// What the Settings page shows of the write-back to the source (ADR 0110): the mode in effect (an old
/// <c>closeOnMerge: true</c> counts as on), the events with a rule, the last run of the automation and the last writes.
/// </summary>
public sealed record IntakeWriteBackView(string Mode, IReadOnlyList<string> ModeChoices, bool FromCloseOnMerge, IReadOnlyList<string> Rules, WriteBackLastRun? LastRun, IReadOnlyList<WriteBackLogEntry> Recent);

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
            last is { } l ? new IntakeLastCheck(l.At, l.Note) : null, imported, "the gh CLI you are signed in with (no token stored)", github.CloseOnMerge, github.EffectiveAutoQueue, IntakeAutoQueue.All,
            WriteBackOf(scope));
    }

    private IntakeWriteBackView WriteBackOf(ProjectScope scope)
    {
        var config = scope.Settings.Read().Config;
        var effective = config.Sync.WriteBack.WithCloseOnMerge(config.Intake.Github.CloseOnMerge);
        var run = schedules.LastRun(scope, ScheduleKinds.SourceWriteBackId);
        var outbox = new SyncOutbox(Autopilot.Core.Local.ProjectPaths.WriteBackOutboxFolder(scope.Project.RepositoryFolder, scope.DataFolder));
        return new IntakeWriteBackView(effective.Mode, WriteBackModes.All, !ReferenceEquals(effective, config.Sync.WriteBack),
            [.. effective.Events.Where(e => e.Value is { IsEmpty: false }).Select(e => e.Key)],
            run is null ? null : new WriteBackLastRun(run.FinishedAt ?? run.StartedAt, run.State, run.Summary ?? string.Empty),
            WriteBackLog.Last(outbox, 5));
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

        if (body.WriteBack is { } mode)
        {
            SaveWriteBackMode(scope, mode);
        }

        var all = scope.Settings.Read().Config;
        var saved = all.Intake.Github;
        await schedules.SyncGithubIntakeAsync(scope, saved.Enabled, saved.IntervalMinutes, ct).ConfigureAwait(false);
        await schedules.SyncSourceWriteBackAsync(scope, all.Sync.WriteBack.WithCloseOnMerge(saved.CloseOnMerge).Enabled, ct).ConfigureAwait(false);
        return Get(scope);
    }

    /// <summary>
    /// Sets <c>sync.writeBack.mode</c>. Switching it on writes the default GitHub rule on <c>released</c> when the project has none, and
    /// moves an old <c>closeOnMerge: true</c> over to these keys (ADR 0110, section 6), so the page writes only the new keys.
    /// </summary>
    private static void SaveWriteBackMode(ProjectScope scope, string mode)
    {
        mode = mode.Trim().ToLowerInvariant();
        if (!WriteBackModes.All.Contains(mode))
        {
            throw new WorkspaceException($"The write-back mode is \"{mode}\". Use one of: {string.Join(", ", WriteBackModes.All)}.");
        }

        var config = scope.Settings.Read().Config;
        var writeBack = new JsonObject { ["mode"] = mode };
        if (mode != WriteBackModes.Off && !config.Sync.WriteBack.Events.Keys.Any(k => string.Equals(k, SyncEvents.Released, StringComparison.OrdinalIgnoreCase)))
        {
            writeBack["events"] = new JsonObject
            {
                [SyncEvents.Released] = new JsonObject { ["comment"] = SyncWriteBackConfig.LegacyReleasedComment, ["close"] = WriteBackCloseReasons.Completed, ["source"] = "github" },
            };
        }

        var change = new JsonObject { ["sync"] = new JsonObject { ["writeBack"] = writeBack } };
        if (config.Intake.Github.CloseOnMerge)
        {
            change["intake"] = new JsonObject { ["github"] = new JsonObject { ["closeOnMerge"] = false } };
        }

        scope.Settings.Save(change);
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
