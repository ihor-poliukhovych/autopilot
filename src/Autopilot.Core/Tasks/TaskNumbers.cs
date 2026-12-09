namespace Autopilot.Core.Tasks;

/// <summary>The values of <c>tasks.numbers</c> (ADR 0132).</summary>
public static class TaskNumbers
{
    public const string Local = "local";
    public const string Tracker = "tracker";

    public static bool IsTracker(string? value) => string.Equals(value?.Trim(), Tracker, StringComparison.OrdinalIgnoreCase);
}
