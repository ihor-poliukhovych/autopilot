using Autopilot.Core.Knowledge;

namespace Autopilot.AzureDevOps;

/// <summary>The knowledge base pull request on Azure DevOps: the open one of the branch is updated, else a draft one is opened.</summary>
public sealed class AzureDevOpsKbPullRequests(IAzureDevOpsPullRequests pullRequests) : IKbPullRequests
{
    public async Task<KbPullRequest> EnsureDraftAsync(KbPullRequestRequest request, CancellationToken ct)
    {
        var draft = await pullRequests.EnsureDraftAsync(new DraftPullRequestRequest(request.Branch, request.BaseBranch, request.Title, request.Body, null), ct).ConfigureAwait(false);
        if (!draft.Created)
        {
            draft = await pullRequests.UpdateDescriptionAsync(draft.PullRequestId, request.Body, request.Title, ct).ConfigureAwait(false);
        }

        return new KbPullRequest(draft.PullRequestId, draft.WebUrl, draft.Created);
    }

    public async Task<bool> IsOpenAsync(int number, CancellationToken ct) =>
        string.Equals(await pullRequests.GetStatusAsync(number, ct).ConfigureAwait(false), "active", StringComparison.OrdinalIgnoreCase);
}
