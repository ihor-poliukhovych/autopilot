using Autopilot.Core.Config;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;

namespace Autopilot.Cli.Commands;

/// <summary>
/// Runs the project's <c>verify.checkCommand</c> for tasks that got <c>deployed:&lt;env&gt;</c> (ADR 0170). No agent run. <c>schedule tick</c>
/// calls it on every tick; a project without a check command, or whose tasks live in a tracker, does nothing.
/// </summary>
internal static class VerifyCheckHost
{
    /// <summary>Runs the due checks and prints one line each. A failure to run is a warning on the error stream, never a failed command.</summary>
    public static async Task RunAsync(CliContext context, ProjectTarget target, CancellationToken ct)
    {
        try
        {
            if (RunnerFor(target) is not { } runner)
            {
                return;
            }

            foreach (var outcome in await runner.RunDueAsync(ct).ConfigureAwait(false))
            {
                await context.Out.WriteLineAsync(outcome.Line).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await context.Error.WriteLineAsync($"Verify check skipped: {ex.Message}").ConfigureAwait(false);
        }
    }

    /// <summary>The runner for a project, or null when it keeps no local tasks or has no check command.</summary>
    public static VerifyCheckRunner? RunnerFor(ProjectTarget target)
    {
        var (project, workspace) = target.RequireRegistered();
        if (target.LocalTasks is not { } tasks)
        {
            return null;
        }

        var config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
        if (config.Verify.CheckCommand is not { Count: > 0 })
        {
            return null;
        }

        return new VerifyCheckRunner(tasks, config.Verify, target.RepoRoot, number =>
            IntegrationService.StoredMerges(workspace, project.Key).LastOrDefault(m => m.WorkItemId == number.ToString(System.Globalization.CultureInfo.InvariantCulture))?.Commit);
    }
}
