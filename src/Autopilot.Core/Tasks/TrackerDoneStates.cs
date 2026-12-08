namespace Autopilot.Core.Tasks;

/// <summary>
/// Which states of a tracker item mean that its work is finished (ADR 0078). A tracker module may bring its own list
/// (the <c>doneStates</c> setting); without one the built-in list applies. Letter case and surrounding spaces do not count.
/// </summary>
public static class TrackerDoneStates
{
    /// <summary>The states that count as finished when the project configures none.</summary>
    public static readonly IReadOnlyList<string> BuiltIn = ["Closed", "Done", "Removed", "Resolved", "Completed"];

    /// <summary>True when <paramref name="state"/> is in <paramref name="configured"/>, or in <see cref="BuiltIn"/> when that list is null or empty.</summary>
    public static bool IsDone(string? state, IReadOnlyCollection<string>? configured = null) =>
        state is not null && Contains(configured is { Count: > 0 } ? configured : BuiltIn, state);

    /// <summary>True when <paramref name="state"/> is one of <paramref name="states"/>, ignoring letter case and surrounding spaces.</summary>
    public static bool Contains(IEnumerable<string> states, string? state)
    {
        ArgumentNullException.ThrowIfNull(states);
        var name = state?.Trim();
        return !string.IsNullOrEmpty(name) && states.Any(s => string.Equals(s.Trim(), name, StringComparison.OrdinalIgnoreCase));
    }
}
