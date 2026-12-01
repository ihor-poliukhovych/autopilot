using Autopilot.Core.Pipeline;

namespace Autopilot.Core.Runs;

/// <summary>
/// The run outcomes that leave a draft behind. This is the one list: the pool merges only such a result, and the UI
/// shows "Review draft" only for such a run. Every other outcome (rejected, failed, not ready, not found, and any
/// word an older or newer version stored) made no draft.
/// </summary>
public static class DraftOutcomes
{
    private static readonly HashSet<string> All = new(StringComparer.OrdinalIgnoreCase) { nameof(ImplementOutcome.Published) };

    /// <summary>For the outcome of a run that just ended.</summary>
    public static bool Contains(ImplementOutcome outcome) => Contains(outcome.ToString());

    /// <summary>For a stored outcome (<see cref="RunRecord.Outcome"/>), compared without regard to case.</summary>
    public static bool Contains(string? outcome) => outcome is not null && All.Contains(outcome);
}
