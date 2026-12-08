namespace Autopilot.Core.Gate;

/// <summary>The paths a task may change (ADR 0061): a <c>Paths:</c> line in the task text wins over triage's <c>TaskPaths</c>.</summary>
public static class TaskScope
{
    public static TriageResult WithDeclaredPaths(TriageResult triage, string? body)
    {
        ArgumentNullException.ThrowIfNull(triage);
        var declared = Pool.PoolTaskHints.PathsFrom(body ?? string.Empty);
        return declared.Count > 0 ? triage with { TaskPaths = declared } : triage;
    }

    /// <summary>
    /// True when <paramref name="path"/> is the mockup file that Autopilot's own Spec step writes and commits for task
    /// <paramref name="workItemId"/> (task 856). The task's paths always allow it, whatever they say; another task's mockup is
    /// not allowed. The path is compared as a plain string, never as a glob, so an id cannot widen what is allowed.
    /// </summary>
    public static bool IsOwnMockup(string path, string? workItemId) =>
        !string.IsNullOrWhiteSpace(workItemId)
        && string.Equals(Paths.GlobMatcher.Normalize(path), Spec.SpecSection.MockupPath(workItemId.Trim()), StringComparison.OrdinalIgnoreCase);
}
