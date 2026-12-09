namespace Autopilot.Core.Config;

/// <summary>How the project's local tasks are kept (config key <c>tasks</c>).</summary>
public sealed record TasksConfig
{
    /// <summary>
    /// A new task without a parent goes into the group named by the Conventional Commits scope of its title. On by
    /// default. A tracker project is never grouped this way.
    /// </summary>
    public bool AutoGroup { get; init; } = true;

    /// <summary>
    /// Which number names a copy of a tracker item on the command line and in messages: <c>local</c> (the copy's own number,
    /// the default) or <c>tracker</c> (the item's number in the tracker). Only tracker projects use it (ADR 0132).
    /// </summary>
    public string Numbers { get; init; } = Autopilot.Core.Tasks.TaskNumbers.Local;
}
