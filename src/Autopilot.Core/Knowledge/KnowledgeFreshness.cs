namespace Autopilot.Core.Knowledge;

public enum FreshnessState { Fresh, MayBeStale, Reviewed }

/// <param name="SinceTask">For MayBeStale: the last task that changed the entry, when known.</param>
/// <param name="ReviewedOn">For Reviewed: the review date.</param>
public sealed record Freshness(FreshnessState State, string? SinceTask = null, DateOnly? ReviewedOn = null)
{
    public string Describe() => State switch
    {
        FreshnessState.Reviewed => $"reviewed on {ReviewedOn:yyyy-MM-dd}",
        FreshnessState.MayBeStale => SinceTask is null ? "may be stale" : $"may be stale since task {SinceTask}",
        _ => "fresh",
    };
}

public static class KnowledgeFreshness
{
    public const int DefaultStaleAfterDays = 90;

    /// <summary>
    /// Reviewed: a review date on or after the last update. Otherwise may-be-stale when the entry has
    /// no update date or was updated more than <paramref name="staleAfterDays"/> ago (naming the last
    /// source task). Otherwise fresh.
    /// </summary>
    public static Freshness Evaluate(KbEntry entry, DateOnly today, int staleAfterDays = DefaultStaleAfterDays)
    {
        if (entry.Reviewed is { } r && (entry.Updated is not { } u || r >= u))
            return new Freshness(FreshnessState.Reviewed, ReviewedOn: r);

        var lastTask = entry.Sources.Count > 0 ? entry.Sources[^1] : null;
        if (entry.Updated is not { } updated || today.DayNumber - updated.DayNumber > staleAfterDays)
            return new Freshness(FreshnessState.MayBeStale, lastTask);
        return new Freshness(FreshnessState.Fresh);
    }
}
