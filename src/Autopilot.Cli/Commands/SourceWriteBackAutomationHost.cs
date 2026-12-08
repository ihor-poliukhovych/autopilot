using Autopilot.Core.Config;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Sync;

namespace Autopilot.Cli.Commands;

/// <summary>
/// Runs the built-in <c>source-writeback</c> automation (ADR 0110) in the process of <c>schedule run source-writeback</c>: it
/// reads the event log, stores and applies the write-backs of <c>sync.writeBack</c> and answers with a short report. No agent run.
/// </summary>
internal static class SourceWriteBackAutomationHost
{
    public static async Task<BuiltInResult> RunAsync(CliContext context, ProjectTarget target, CancellationToken ct)
    {
        var (project, workspace) = target.RequireRegistered();
        var clock = TimeProvider.System;
        AutopilotConfig Read() => ConfigLoader.Load(target.RepoRoot, target.DataFolder);
        try
        {
            Read();
        }
        catch (ConfigException ex)
        {
            return new BuiltInResult(false, "The settings could not be read, nothing was written: " + ex.Message);
        }

        var service = ProjectServices.CreateWriteBack(project.Key, target, context, Read, clock);
        var automation = new SourceWriteBackAutomation(TaskEventLog.For(workspace, project.Key), service, () => ProjectServices.EffectiveWriteBack(Read()), clock);
        var report = await automation.RunAsync(ct).ConfigureAwait(false);
        return new BuiltInResult(report.Succeeded, report.Text);
    }
}
