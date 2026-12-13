namespace Autopilot.Core.Pool;

/// <summary>The one line that says no pool run is alive while tasks wait in the pool (task 1034).</summary>
public static class PoolNoRun
{
    /// <summary>"No pool run is alive; 1 task waits in the pool since 23:11." Null when nothing waits.</summary>
    public static string? Line(int waiting, DateTimeOffset? since) =>
        waiting <= 0
            ? null
            : $"No pool run is alive; {waiting} {(waiting == 1 ? "task waits" : "tasks wait")} in the pool"
              + (since is { } at ? $" since {at.ToLocalTime():HH:mm}" : string.Empty) + ".";
}
