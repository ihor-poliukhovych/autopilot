using Autopilot.Core.Config;
using Autopilot.Core.Jobs;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Triage;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>
/// The site's look at the triage rules. When it starts and a project has not yet seen the current triage prompt
/// version, one background job triages that project's stale needs-human items again, within <c>triage.autoRetriageMax</c>
/// and the daily agent-run budget. Saving settings does not start it. The pool makes the same check when it starts; the
/// version stored in the workspace makes the second look do nothing.
/// </summary>
public sealed class AutoRetriageWatcher(WebUiOptions options, ProjectScopes scopes, string? promptVersion = null)
{
    /// <summary>Checks every project once. Returns the keys of the projects where a re-triage job was started.</summary>
    public async Task<IReadOnlyList<string>> CheckAsync(CancellationToken ct)
    {
        var started = new List<string>();
        foreach (var project in new ProjectRegistry(options.Workspace).List())
        {
            try
            {
                var scope = scopes.Get(project.Key);
                var config = ConfigLoader.Load(project.RepositoryFolder, scope.DataFolder);
                var trigger = new AutoRetriageTrigger(new WorkspaceSettings(options.Workspace), project.Key, promptVersion);
                if (!await trigger.TakeAsync(config.Triage, scope.CreateList().ListAsync, ct).ConfigureAwait(false)
                    || scope.Jobs.List().Any(j => j.IsActive && j.Kind == JobKinds.RetriageStale))
                {
                    continue;
                }

                scope.Jobs.Start(
                    "stale",
                    options.Launcher,
                    options.Program.File,
                    jobId => [.. options.Program.Arguments, "inbox", "retriage-stale", "--job", jobId, "--project", project.Key, "--workspace", options.Workspace.Root],
                    JobDefaults.WorkingDirectory(options.Workspace),
                    JobKinds.RetriageStale);
                started.Add(project.Key);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A project that cannot be read now (a tracker that is down, a bad config) is looked at again at the next start.
                options.RequestLog?.Invoke($"auto re-triage of {project.Key}: {ex.Message}");
            }
        }

        return started;
    }
}
