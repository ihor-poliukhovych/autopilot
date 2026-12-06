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
}
