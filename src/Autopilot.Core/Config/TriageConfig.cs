namespace Autopilot.Core.Config;

/// <summary>Settings of triage itself (not of the pool's background triage, see <c>pool.triage</c>).</summary>
public sealed record TriageConfig
{
    public const int DefaultAutoRetriageMax = 20;

    /// <summary>
    /// When true (the default) the first time the site or the pool sees a new triage prompt version, one background job
    /// triages the needs-human items whose triage is stale because of it. False: only the manual Re-triage action does.
    /// </summary>
    public bool AutoRetriageOnRulesChange { get; init; } = true;

    /// <summary>At most this many items are re-triaged per new prompt version; the rest stay stale. 0 re-triages none.</summary>
    public int AutoRetriageMax { get; init; } = DefaultAutoRetriageMax;
}
