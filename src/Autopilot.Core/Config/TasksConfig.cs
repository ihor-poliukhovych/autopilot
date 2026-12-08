namespace Autopilot.Core.Config;

/// <summary>How the project's local tasks are kept (config key <c>tasks</c>).</summary>
public sealed record TasksConfig
{
    /// <summary>
    /// A new task without a parent goes into the group named by the Conventional Commits scope of its title. On by
    /// default. A tracker project is never grouped this way.
    /// </summary>
    public bool AutoGroup { get; init; } = true;
}
