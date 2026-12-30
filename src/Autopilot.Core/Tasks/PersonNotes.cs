namespace Autopilot.Core.Tasks;

/// <summary>
/// The comments a person (or the pool master) wrote on a local task after its last implementer run. They go into the
/// implementer and reviewer prompts as binding points (ADR 0268). Comments of Autopilot itself and comments that came from a
/// tracker are never included: a tracker's text stays untrusted prompt data (ADR 0123, ADR 0215).
/// </summary>
public static class PersonNotes
{
    /// <summary>The author of a comment of the pool master (<c>PipelinePoolTasks</c>).</summary>
    public const string PoolMasterAuthor = "pool master";

    /// <summary>
    /// The start of the comment that approves held assertion changes (<c>ParkedEndings</c>). It is a decision, not a send-back:
    /// it is left out of the notes, so an approved task goes back to the gate on the same head.
    /// </summary>
    public const string ApprovalPrefix = "Approved the assertion changes the gate held";

    /// <summary>
    /// The bodies, oldest first, of the comments written after <paramref name="lastImplementerRun"/> (all when null) by
    /// <paramref name="person"/> or the pool master and not synced with a tracker.
    /// </summary>
    public static IReadOnlyList<string> After(IEnumerable<TaskComment> comments, DateTimeOffset? lastImplementerRun, string person) =>
        [.. comments
            .Where(c => !c.Synced
                && (lastImplementerRun is null || c.CreatedAt > lastImplementerRun)
                && (string.Equals(c.Author, person, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(c.Author, PoolMasterAuthor, StringComparison.OrdinalIgnoreCase))
                && !string.IsNullOrWhiteSpace(c.Body)
                && !c.Body.StartsWith(ApprovalPrefix, StringComparison.Ordinal))
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id)
            .Select(c => c.Body.Trim())];
}
