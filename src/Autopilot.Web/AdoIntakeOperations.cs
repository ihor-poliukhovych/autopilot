using System.Text.Json.Nodes;
using Autopilot.Core.Config;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>Change of <c>intake.azureDevOps</c>. A null part is left as it is.</summary>
public sealed record AdoIntakeChangeBody(bool? Enabled, int? IntervalMinutes, string? AutoQueue = null);

/// <summary>What the Settings page shows of the Azure DevOps intake. <c>Last</c> is the newest run of the automation.</summary>
public sealed record AdoIntakeView(bool Enabled, int IntervalMinutes, IReadOnlyList<int> IntervalChoices, IntakeLastCheck? Last, string LastState, string AutoQueue, IReadOnlyList<string> AutoQueueChoices);

/// <summary>Reads and writes <c>intake.azureDevOps</c> and runs one check on request (ADR 0175). Azure DevOps is read by the automation only.</summary>
public sealed class AdoIntakeOperations(ScheduleOperations schedules)
{
    public AdoIntakeView Get(ProjectScope scope)
    {
        var ado = scope.Settings.Read().Config.Intake.AzureDevOps;
        var run = schedules.LastRun(scope, ScheduleKinds.AdoIntakeId);
        return new AdoIntakeView(ado.Enabled, ado.IntervalMinutes, IntakeOperations.Choices,
            run is null ? null : new IntakeLastCheck(run.FinishedAt ?? run.StartedAt, (run.Summary ?? string.Empty).Split('\n')[0]), run?.State ?? string.Empty,
            ado.EffectiveAutoQueue, IntakeAutoQueue.All);
    }

    public async Task<AdoIntakeView> SaveAsync(ProjectScope scope, AdoIntakeChangeBody body, CancellationToken ct)
    {
        var change = new JsonObject();
        if (body.Enabled is { } enabled) { change["enabled"] = enabled; }
        if (body.IntervalMinutes is { } interval) { change["intervalMinutes"] = interval; }
        if (body.AutoQueue is { } autoQueue) { change["autoQueue"] = autoQueue; }
        if (change.Count > 0)
        {
            scope.Settings.Save(new JsonObject { ["intake"] = new JsonObject { ["azureDevOps"] = change } });
        }

        var saved = scope.Settings.Read().Config.Intake.AzureDevOps;
        await schedules.SyncAdoIntakeAsync(scope, saved.Enabled, saved.IntervalMinutes, ct).ConfigureAwait(false);
        return Get(scope);
    }

    /// <summary>"Check now": runs the automation once in the background (<c>schedule run ado-intake</c>). Refused while it is off or a run is going.</summary>
    public async Task<AdoIntakeView> CheckNowAsync(ProjectScope scope, CancellationToken ct)
    {
        var ado = scope.Settings.Read().Config.Intake.AzureDevOps;
        if (!ado.Enabled)
        {
            throw new WorkspaceException("The Azure DevOps intake is off. Switch it on first.");
        }

        await schedules.SyncAdoIntakeAsync(scope, true, ado.IntervalMinutes, ct).ConfigureAwait(false);
        schedules.Run(scope, ScheduleKinds.AdoIntakeId);
        return Get(scope);
    }
}
