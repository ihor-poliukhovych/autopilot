using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.PullRequests;
using Autopilot.Core.Runs;

namespace Autopilot.Web;

/// <summary>One draft that was made by the local publisher and waits: where it is, in words (task 1134).</summary>
public sealed record PoolDraftView(string Id, string Title, string Branch, string Text);

/// <summary>The auto-merge decision of one task's pull request: on, or off with the reason (ADR 0235).</summary>
public sealed record PoolAutoMergeView(string Id, string Title, bool On, string Reason, bool SwitchOffFailed = false)
{
    public static IReadOnlyList<PoolAutoMergeView> For(AutoMergeStore store, IReadOnlyDictionary<string, string> titles) =>
        [.. store.All().Select(p => new PoolAutoMergeView(p.Key, titles.GetValueOrDefault(p.Key, p.Key), p.Value.On, p.Value.Reason, p.Value.SwitchOffFailed))];
}

/// <summary>The win and shipping-risk ratings of one published pull request that waits for a merge decision (ADR 0246).</summary>
public sealed record PoolRatingView(string Id, string Title, ChangeRating? Win, ChangeRating? ShippingRisk)
{
    /// <summary>The waiting (not merged) published pull requests with a rating, best first: high win before lower, then low risk before higher.</summary>
    public static IReadOnlyList<PoolRatingView> For(ChangeRatingStore store, IReadOnlySet<string> mergedIds, IReadOnlyDictionary<string, string> titles) =>
        [.. store.All().Where(p => !mergedIds.Contains(p.Key))
            .OrderBy(p => ChangeRatings.Rank(p.Value)).ThenBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => new PoolRatingView(p.Key, titles.GetValueOrDefault(p.Key, p.Key), p.Value.Win, p.Value.ShippingRisk))];
}

/// <summary>
/// Where the drafts of the project go (task 1134, ADR 0229): the publisher type, whether it pushes (so "PRs go to main" is true),
/// and the drafts that are still local branches. <see cref="CanPublish"/> is true when the publisher pushes and a draft waits.
/// </summary>
public sealed record PoolPublisherView(string Type, bool Pushes, IReadOnlyList<PoolDraftView> LocalDrafts, bool CanPublish)
{
    public static PoolPublisherView For(AutopilotConfig config, IEnumerable<RunRecord> lastRuns, IReadOnlySet<string> integratedIds, IReadOnlyDictionary<string, string> titles)
    {
        var pushes = LocalPublisherWarning.PublisherPushes(config);
        var drafts = lastRuns.Where(DraftPublishing.IsLocalDraft).Where(r => !integratedIds.Contains(r.WorkItemId)).OrderBy(r => r.Id)
            .Select(r => new PoolDraftView(r.WorkItemId, titles.GetValueOrDefault(r.WorkItemId, r.WorkItemId), r.Branch!, LocalPublisherWarning.NotPushed(r.Branch!))).ToList();
        return new PoolPublisherView(config.Modules.Publisher.Type, pushes, drafts, pushes && drafts.Count > 0);
    }
}
