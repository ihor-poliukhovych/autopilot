using System.Globalization;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Pool;

/// <summary>
/// The one place that reads the id of a <c>depends-on:N</c> label (#1073). The pool, triage and <c>task label</c> all ask
/// here, so the check of the command and the wait of the pool cannot disagree.
/// </summary>
public static class DependencyIds
{
    /// <summary>The task source name for a project whose work items are tracker items (anything but local).</summary>
    public static string SourceOf(IWorkItemSource items) =>
        items is LocalTaskWorkItemSource ? ProjectRegistry.LocalSource : "tracker";

    /// <summary>
    /// The id under which the pool waits for the task named by <paramref name="id"/>, or null when the pool cannot resolve it.
    /// With the local task source (also for tasks imported from GitHub) the id is the Autopilot task number; with a tracker it
    /// is the tracker id of a copy in <paramref name="tasks"/>.
    /// </summary>
    public static string? Resolve(string taskSource, LocalTaskService tasks, string id)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        id = (id ?? string.Empty).Trim();
        if (string.Equals(taskSource, ProjectRegistry.LocalSource, StringComparison.OrdinalIgnoreCase))
        {
            return LocalTaskService.TryParseNumber(id, out var number) && tasks.Get(number) is not null
                ? number.ToString(CultureInfo.InvariantCulture)
                : null;
        }

        return tasks.FindByExternalId(id) is null ? null : id;
    }

    /// <summary>
    /// For an id the pool cannot resolve: the id of the same label that it can, when the id names another number of an existing
    /// task (the tracker id of a task number, or the issue number of a GitHub import); otherwise null.
    /// </summary>
    public static string? Alternative(string taskSource, LocalTaskService tasks, string id)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        id = (id ?? string.Empty).Trim();
        if (Resolve(taskSource, tasks, id) is not null)
        {
            return null;
        }

        if (string.Equals(taskSource, ProjectRegistry.LocalSource, StringComparison.OrdinalIgnoreCase))
        {
            var byExternal = tasks.FindByExternalId(id) ?? tasks.List(includeClosed: true)
                .FirstOrDefault(t => t.ExternalId is { } e && e.EndsWith("#" + id, StringComparison.OrdinalIgnoreCase));
            return byExternal?.Number.ToString(CultureInfo.InvariantCulture);
        }

        return LocalTaskService.TryParseNumber(id, out var number) && tasks.Get(number) is { ExternalId: { Length: > 0 } external }
            ? external
            : null;
    }
}
