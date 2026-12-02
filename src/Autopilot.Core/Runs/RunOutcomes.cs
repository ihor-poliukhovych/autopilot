using Autopilot.Core.Pipeline;

namespace Autopilot.Core.Runs;

/// <summary>
/// The outcomes a stored run can have, in one place for the pool and the pages. <see cref="RunStore.Record"/> writes
/// <c>ImplementOutcome</c> in lower case; a page reads it back here instead of comparing strings of its own.
/// </summary>
public static class RunOutcomes
{
    public static readonly string Published = Name(ImplementOutcome.Published);
    public static readonly string Rejected = Name(ImplementOutcome.Rejected);
    public static readonly string NotReady = Name(ImplementOutcome.NotReady);
    public static readonly string NotFound = Name(ImplementOutcome.NotFound);
    public static readonly string Failed = Name(ImplementOutcome.Failed);

    /// <summary>The outcomes that make no draft and no change to review.</summary>
    public static readonly IReadOnlyList<string> NoDraft = [Rejected, NotReady, NotFound, Failed];

    private static string Name(ImplementOutcome outcome) => outcome.ToString().ToLowerInvariant();

    public static bool Is(string? outcome, string expected) => string.Equals(outcome, expected, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True only when the run really published a draft: the outcome is Published and the gate passed. Every other
    /// outcome (rejected, not ready, not found, failed, or none) leaves nothing for a person to review.
    /// </summary>
    public static bool MadeDraft(string? outcome, string? gateVerdict) =>
        Is(outcome, Published) && string.Equals(gateVerdict, "passed", StringComparison.OrdinalIgnoreCase);
}
