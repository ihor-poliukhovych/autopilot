using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Jobs;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

public sealed partial class TaskOperations
{
    /// <summary>Starts one implement job in the background. Refused while another run holds the project. <paramref name="noPublish"/> keeps the draft local.</summary>
    public JobRecord Start(ProjectScope scope, string id, bool noPublish = false)
    {
        if (!ProjectPaths.IsValidId(id))
        {
            throw new ArgumentException(ProjectPaths.InvalidIdMessage(id));
        }

        RequireIdle(scope);
        if (scope.Jobs.List().FirstOrDefault(j => j.IsActive && string.Equals(j.WorkItemId, id, StringComparison.Ordinal)) is { } busy)
        {
            throw new ConflictException($"A {busy.Kind} job is already running on task {id}. Wait for it to end.");
        }

        return scope.Jobs.Start(
            id,
            options.Launcher,
            options.Program.File,
            jobId => [.. options.Program.Arguments, "implement", id, "--job", jobId, "--project", scope.Project.Key, "--workspace", scope.Workspace.Root, .. (noPublish ? new[] { "--no-publish" } : [])],
            JobDefaults.WorkingDirectory(scope.Workspace));
    }

    /// <summary>
    /// Starts the triage of one item as a background job, so the page can follow it and show the error when it
    /// fails. One triage runs at a time: it uses one worktree. Asking again for the item that is being triaged
    /// returns that job.
    /// </summary>
    public JobRecord StartTriage(ProjectScope scope, string id, bool recordLocal = false)
    {
        if (!ProjectPaths.IsValidId(id))
        {
            throw new ArgumentException(ProjectPaths.InvalidIdMessage(id));
        }

        if (scope.Jobs.List().FirstOrDefault(j => j.IsActive && j.Kind == JobKinds.Triage) is { } running)
        {
            return running.WorkItemId == id
                ? running
                : throw new ConflictException($"Task {running.WorkItemId} is being triaged. Wait for it to end.");
        }

        // A pool (or another process) triages this task already: a second process would only meet its lock.
        if (new TaskRunLock(scope.Workspace, options.IsProcessAlive).TriageHolder(scope.Project.Key, id) is { } holder)
        {
            throw new ConflictException($"Triage of #{id} is already running (process {holder.Pid}); its result shows here when it ends.");
        }

        return scope.Jobs.Start(
            id,
            options.Launcher,
            options.Program.File,
            jobId => [.. options.Program.Arguments, "triage", id, "--job", jobId, "--project", scope.Project.Key, "--workspace", scope.Workspace.Root, .. (recordLocal ? new[] { "--record", "local" } : [])],
            JobDefaults.WorkingDirectory(scope.Workspace),
            JobKinds.Triage);
    }

    /// <summary>
    /// Starts the investigation of one task as a background job (the same shape as <see cref="StartTriage"/>): a read-only agent
    /// writes the report that the task page shows. One investigation runs at a time, like one triage.
    /// </summary>
    public JobRecord StartInvestigate(ProjectScope scope, string id)
    {
        if (!ProjectPaths.IsValidId(id))
        {
            throw new ArgumentException(ProjectPaths.InvalidIdMessage(id));
        }

        if (!InvestigateEnabled(scope))
        {
            throw new ConflictException("Investigations are turned off for this project (investigate.enabled).");
        }

        if (scope.Jobs.List().FirstOrDefault(j => j.IsActive && j.Kind == JobKinds.Investigate) is { } running)
        {
            return running.WorkItemId == id
                ? running
                : throw new ConflictException($"Task {running.WorkItemId} is being investigated. Wait for it to end.");
        }

        return scope.Jobs.Start(
            id,
            options.Launcher,
            options.Program.File,
            jobId => [.. options.Program.Arguments, "investigate", id, "--job", jobId, "--project", scope.Project.Key, "--workspace", scope.Workspace.Root],
            JobDefaults.WorkingDirectory(scope.Workspace),
            JobKinds.Investigate);
    }
}
