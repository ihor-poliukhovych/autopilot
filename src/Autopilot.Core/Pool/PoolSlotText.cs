using System.Globalization;

namespace Autopilot.Core.Pool;

/// <summary>What a running slot is doing, in one line for <c>pool status</c> and the Pool page (task 919).</summary>
public static class PoolSlotText
{
    /// <summary>
    /// "approve: test, 42 min (timeout 120 min)" while the gate runs a command, "approve, 3 min" for a stage without a command.
    /// Null for a slot that is not running or has no stage.
    /// </summary>
    public static string? Describe(PoolSlot slot, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(slot);
        if (slot.State != "running" || string.IsNullOrWhiteSpace(slot.Stage))
        {
            return null;
        }

        if (slot.Step is { LimitMinutes: <= 0 } wait)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{slot.Stage}: {wait.Name}, {Minutes(now - wait.Since)} min");
        }

        if (slot.Step is { } step)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{slot.Stage}: {step.Name}, {Minutes(now - step.Since)} min (timeout {step.LimitMinutes} min)");
        }

        return slot.StageSince is { } since
            ? string.Create(CultureInfo.InvariantCulture, $"{slot.Stage}, {Minutes(now - since)} min")
            : slot.Stage;
    }

    private static int Minutes(TimeSpan span) => Math.Max(0, (int)Math.Floor(span.TotalMinutes));
}
