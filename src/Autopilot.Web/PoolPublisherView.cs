using Autopilot.Core.Config;
using Autopilot.Core.PullRequests;
using Autopilot.Core.Runs;

namespace Autopilot.Web;

/// <summary>One draft that was made by the local publisher and waits: where it is, in words (task 1134).</summary>
public sealed record PoolDraftView(string Id, string Title, string Branch, string Text);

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
