using Autopilot.Core.Process;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Updates;
using Autopilot.Core.Workspace;
using Workspace = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Cli.Commands;

/// <summary>
/// The scheduled jobs of the workspace that start an older Autopilot than the one installed, and the scheduled runs that
/// failed before they could record a run. Used by <c>doctor</c> (the lines) and <c>update</c> (the same fixes after an install).
/// </summary>
internal static class ScheduledProgramChecks
{
    internal sealed record Stale(string ProjectKey, ScheduledProgramFinding Finding);

    private static Func<string, CancellationToken, Task<ProcessResult>>? VersionRun(CliContext context) =>
        context.ProgramVersionRun ?? (context.DoctorChecksTools ? ScheduledProgramInspector.RunVersionAsync : null);

    /// <summary>Every job of every project of the workspace, looked at once. Empty when the scheduler cannot tell what a job runs.</summary>
    internal static async Task<IReadOnlyList<Stale>> InspectAsync(Workspace workspace, CliContext context, AppVersion reference, Func<string, bool>? skip, CancellationToken ct)
    {
        if (BackendCommands.SchedulerFor(context) is not IJobCommandReader reader || VersionRun(context) is not { } run)
        {
            return [];
        }

        var inspector = new ScheduledProgramInspector(reader, run, context.FileExists);
        var all = new List<Stale>();
        try
        {
            foreach (var project in new ProjectRegistry(workspace).List())
            {
                var names = ScheduledProgramInspector.JobNamesOf(project.Key,
                    new ScheduleService(workspace, project.Key, BackendCommands.SchedulerFor(context)).HasPlan(),
                    new PromptScheduleStore(workspace, project.Key).List());
                foreach (var finding in await inspector.InspectAsync(names, reference, skip, ct).ConfigureAwait(false))
                {
                    all.Add(new Stale(project.Key, finding));
                }
            }
        }
        catch (WorkspaceException)
        {
            // A workspace this build cannot open has its own doctor line.
        }

        return all;
    }

    internal static string FixOf(Stale stale) =>
        ScheduledProgramInspector.FixFor(stale.Finding, stale.ProjectKey, ScheduledProgramInspector.ScheduleIdOf(stale.Finding.JobName, stale.ProjectKey),
            AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

    /// <summary>
    /// ADR 0219: a warning for each job that has no working directory, or whose last start ended in an error code while no run was
    /// recorded (the program never started, so nothing else shows it). Empty when the scheduler cannot tell.
    /// </summary>
    internal static async Task<IReadOnlyList<CheckResult>> HealthLinesAsync(Workspace workspace, CliContext context, CancellationToken ct)
    {
        var lines = new List<CheckResult>();
        if (BackendCommands.SchedulerFor(context) is not IJobHealthReader reader)
        {
            return lines;
        }

        try
        {
            foreach (var project in new ProjectRegistry(workspace).List())
            {
                var prompts = new PromptScheduleStore(workspace, project.Key).List();
                var store = new PromptScheduleStore(workspace, project.Key);
                var plan = await new ScheduleService(workspace, project.Key, BackendCommands.SchedulerFor(context)).ShowAsync(ct).ConfigureAwait(false);
                foreach (var name in ScheduledProgramInspector.JobNamesOf(project.Key, plan is not null, prompts))
                {
                    if (await reader.HealthOfAsync(name, ct).ConfigureAwait(false) is not { } health)
                    {
                        continue;
                    }

                    var id = ScheduledProgramInspector.ScheduleIdOf(name, project.Key);
                    var hasRun = id is not null ? store.Runs(id, 1).Count > 0 : plan?.LastStartedAt is not null;
                    var problems = JobHealthRules.Problems(health, hasRun);
                    if (problems.Count > 0)
                    {
                        lines.Add(new CheckResult(CheckStatus.Warn, "scheduled job", $"'{name}' (project {project.Key}): {string.Join(" and ", problems)}",
                            id is not null
                                ? $"Run 'autopilot schedule on {id} --project {project.Key}' to install the job again."
                                : $"Run 'autopilot schedule set --project {project.Key} --at <time> --yes' (the same options as before) to install the jobs again."));
                    }
                }
            }
        }
        catch (WorkspaceException)
        {
            // A workspace this build cannot open has its own doctor line.
        }

        return lines;
    }

    /// <summary>Issue 1012: a warning for each stored schedule (night, or a prompt schedule that is on) that the scheduler has no job for.</summary>
    internal static async Task<IReadOnlyList<CheckResult>> MissingLinesAsync(Workspace workspace, CliContext context, CancellationToken ct)
    {
        var lines = new List<CheckResult>();
        try
        {
            var scheduler = BackendCommands.SchedulerFor(context);
            foreach (var project in new ProjectRegistry(workspace).List())
            {
                IReadOnlyList<MissingSchedule> found;
                try
                {
                    found = await MissingSchedules.FindAsync(workspace, project.Key, scheduler, ct).ConfigureAwait(false);
                }
                catch (WorkspaceException ex) when (new ScheduleService(workspace, project.Key, scheduler).HasPlan() || new PromptScheduleStore(workspace, project.Key).List().Count > 0)
                {
                    // An unreadable scheduler is unknown, not "missing": say so and go on.
                    lines.Add(new CheckResult(CheckStatus.Warn, "schedule state unknown",
                        $"{scheduler.Description} could not be read for project {project.Key}: {ex.Message}",
                        "Fix the reason (for example run 'crontab -l' by hand), then run doctor again."));
                    continue;
                }

                foreach (var missing in found)
                {
                    lines.Add(new CheckResult(CheckStatus.Warn, "schedule not installed",
                        $"{missing.Description} is stored in the workspace but {scheduler.Description} has no job '{missing.JobName}' for it (project {project.Key})",
                        $"Run '{MissingSchedules.ReinstallCommand(project.Key)}' to install it again."));
                }
            }
        }
        catch (WorkspaceException)
        {
            // A workspace this build cannot open has its own doctor line.
        }

        return lines;
    }

    /// <summary>The doctor lines: one failed line per job that starts another build or cannot start, one per failure marker, or one OK line.</summary>
    internal static async Task<IReadOnlyList<CheckResult>> DoctorLinesAsync(Workspace workspace, CliContext context, CancellationToken ct)
    {
        var lines = new List<CheckResult>();
        var found = await InspectAsync(workspace, context, AppVersion.Current(), null, ct).ConfigureAwait(false);
        foreach (var stale in found.Where(s => s.Finding.IsProblem))
        {
            lines.Add(new CheckResult(CheckStatus.Fail, "scheduled job", $"{ScheduledProgramInspector.Describe(stale.Finding)} (project {stale.ProjectKey})", FixOf(stale)));
        }

        if (found.Count > 0 && lines.Count == 0)
        {
            lines.Add(new CheckResult(CheckStatus.Ok, "scheduled jobs", $"{found.Count} job(s) start this version of Autopilot or a newer one"));
        }

        lines.AddRange(await HealthLinesAsync(workspace, context, ct).ConfigureAwait(false));
        lines.AddRange(await MissingLinesAsync(workspace, context, ct).ConfigureAwait(false));
        try
        {
            foreach (var project in new ProjectRegistry(workspace).List())
            {
                foreach (var (id, failure) in ScheduleFailureMarkers.ReadAll(workspace.Root, project.Key))
                {
                    lines.Add(new CheckResult(CheckStatus.Fail, "scheduled run",
                        $"{ScheduleFailureMarkers.DisplayName(id)} of project {project.Key} could not start at {failure.At.ToLocalTime():yyyy-MM-dd HH:mm} (Autopilot {failure.Version}): {failure.Message}",
                        "Fix the reason; the next successful scheduled run of the schedule clears this line."));
                }
            }
        }
        catch (WorkspaceException)
        {
            // See above.
        }

        return lines;
    }

    /// <summary>
    /// After an install: the scheduled jobs that start another program than the new install and are older than it. The job paths
    /// are not rewritten (this command did not write them); each line says how to fix it. Prints nothing when all is well.
    /// </summary>
    internal static async Task ReportAfterUpdateAsync(Workspace workspace, CliContext context, string installedProgram, CancellationToken ct)
    {
        var run = VersionRun(context);
        if (run is null)
        {
            return;
        }

        AppVersion? installed;
        try
        {
            installed = ScheduledProgramInspector.VersionOf(await run(installedProgram, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            installed = null;
        }

        if (installed is null)
        {
            return;
        }

        var stale = (await InspectAsync(workspace, context, installed, exe => Autopilot.Core.Paths.SamePathComparer.Same(exe, installedProgram), ct).ConfigureAwait(false))
            .Where(s => s.Finding.IsProblem).ToList();
        if (stale.Count == 0)
        {
            return;
        }

        await context.Out.WriteLineAsync($"{stale.Count} scheduled job(s) do not start the Autopilot you just installed ({installed.Display}) and will fail or run old code:").ConfigureAwait(false);
        foreach (var s in stale)
        {
            await context.Out.WriteLineAsync($"  {ScheduledProgramInspector.Describe(s.Finding)} (project {s.ProjectKey})").ConfigureAwait(false);
            await context.Out.WriteLineAsync("    " + FixOf(s)).ConfigureAwait(false);
        }
    }
}

public static partial class DoctorCommand
{
    /// <summary>Adds the lines about scheduled jobs and failed scheduled runs after the other checks and prints them.</summary>
    internal static async Task<IReadOnlyList<CheckResult>> WithScheduleChecksAsync(IReadOnlyList<CheckResult> results, Workspace? workspace, CliContext context, CancellationToken ct)
    {
        // The unit belongs to the user, not to a project: it is checked also when doctor has no workspace.
        var lines = workspace is null ? new List<CheckResult>() : (await ScheduledProgramChecks.DoctorLinesAsync(workspace, context, ct).ConfigureAwait(false)).ToList();
        var folders = context.UserFolders ?? (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        if (UiAutostart.UnitCheck(context.AutostartSystem ?? UiAutostart.Current(), folders.Home) is { } unit)
        {
            lines.Add(unit);
        }

        if (lines.Count == 0)
        {
            return results;
        }

        foreach (var line in lines)
        {
            await context.Out.WriteLineAsync(Format(line)).ConfigureAwait(false);
        }

        return [.. results, .. lines];
    }
}
