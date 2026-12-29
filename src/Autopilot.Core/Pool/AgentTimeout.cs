namespace Autopilot.Core.Pool;

/// <summary>
/// The error an agent run ends with when it runs out of its time (<c>roles.&lt;role&gt;.timeoutMinutes</c>). The pipeline commits what
/// the run had done as "not finished", and the pool lets the next attempt continue it: the first timeout of a task is not a failure.
/// </summary>
public static class AgentTimeout
{
    private const string Marker = "did not finish within";

    public static string Message(TimeSpan limit) =>
        AgentKill.ByAutopilot("Claude Code", "time limit: the role's timeoutMinutes", $"{Marker} {(int)Math.Round(limit.TotalMinutes)} minutes");

    /// <summary>True when <paramref name="message"/> is the timeout error (the pipeline wraps it in its own words).</summary>
    public static bool IsTimeout(string? message) =>
        message is not null && message.Contains($"Claude Code {Marker}", StringComparison.Ordinal);
}
