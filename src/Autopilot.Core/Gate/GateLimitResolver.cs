using Autopilot.Core.Config;

namespace Autopilot.Core.Gate;

/// <summary>Optional pool-level overrides of the two gate size limits. Null means "use the project value".</summary>
public sealed record PoolGateLimits(int? MaxFilesChanged = null, int? MaxSourceLinesChanged = null);

/// <summary>The effective gate size limits and which of them came from the pool.</summary>
public sealed record EffectiveGateLimits(
    int MaxFilesChanged,
    int MaxSourceLinesChanged,
    bool MaxFilesChangedFromPool,
    bool MaxSourceLinesChangedFromPool)
{
    public bool MaxFilesChangedFromTask { get; init; }
    public bool MaxSourceLinesChangedFromTask { get; init; }
}

public static class GateLimitResolver
{
    /// <summary>
    /// Resolves each limit on its own: a positive task override wins, then a positive pool value, then a
    /// positive project value, else the built-in default. Non-positive values are not valid and are ignored.
    /// </summary>
    public static EffectiveGateLimits Resolve(PoolGateLimits? pool, GateConfig? project, TaskGateOverride? task = null)
    {
        var defaults = new GateConfig();
        var (files, filesPool) = Pick(pool?.MaxFilesChanged, project?.MaxFilesChanged, defaults.MaxFilesChanged);
        var (source, sourcePool) = Pick(pool?.MaxSourceLinesChanged, project?.MaxSourceLinesChanged, defaults.MaxSourceLinesChanged);
        var filesTask = task?.MaxFilesChanged is > 0;
        var sourceTask = task?.MaxSourceLinesChanged is > 0;
        return new EffectiveGateLimits(
            filesTask ? task!.MaxFilesChanged!.Value : files,
            sourceTask ? task!.MaxSourceLinesChanged!.Value : source,
            filesPool && !filesTask,
            sourcePool && !sourceTask)
        {
            MaxFilesChangedFromTask = filesTask,
            MaxSourceLinesChangedFromTask = sourceTask,
        };
    }

    private static (int Value, bool FromPool) Pick(int? pool, int? project, int fallback)
    {
        if (pool is > 0)
            return (pool.Value, true);
        if (project is > 0)
            return (project.Value, false);
        return (fallback, false);
    }
}
