using Autopilot.Core.Jobs;
using Autopilot.Core.Pool;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Updates;

/// <summary>A project whose work an update would interrupt, and why.</summary>
public sealed record BusyProject(string Key, string Reason);

/// <summary>Finds work in progress in any project of the workspace: a run, a job or a pool that still beats.</summary>
public static class UpdateGuard
{
    public static IReadOnlyList<BusyProject> Busy(Workspace.Workspace workspace, Func<int, bool>? isAlive = null, DateTimeOffset? now = null)
    {
        var alive = isAlive ?? ProjectRunLock.IsAlive;
        var time = now ?? TimeProvider.System.GetUtcNow();
        var busy = new List<BusyProject>();
        IReadOnlyList<ProjectRecord> projects;
        try
        {
            projects = new ProjectRegistry(workspace).List();
        }
        catch (WorkspaceTooNewException)
        {
            // Pool state lives in the database this older build cannot read; the caller says so. Nothing to report as busy.
            return busy;
        }

        foreach (var project in projects)
        {
            var key = project.Key;
            if (new ProjectRunLock(workspace, alive).Holder(key) is { } holder)
            {
                busy.Add(new BusyProject(key, $"a run is active ({holder.Owner})"));
                continue;
            }

            if (new JobService(workspace, key, alive).List().Any(j => j.IsActive))
            {
                busy.Add(new BusyProject(key, "a job is running"));
                continue;
            }

            if (new PoolStateStore(workspace, key).Beats().Any(b => alive(b.Pid) && time - b.At <= PoolStateStore.DefaultStaleAfter))
            {
                busy.Add(new BusyProject(key, "the pool is running"));
            }
        }

        return busy;
    }

    /// <summary>One sentence that says what blocks the update, or null when nothing does.</summary>
    public static string? Sentence(IReadOnlyList<BusyProject> busy) =>
        busy.Count == 0
            ? null
            : "Not now: " + string.Join("; ", busy.Select(b => $"in project {b.Key} {b.Reason}")) + ". Pause the pool and update when the agents finish (autopilot update --wait; in the app: \"Pause, update when the agents finish\"), or stop the agents and update now (autopilot update --force; in the app: \"Update now, stop the agents\").";
}
