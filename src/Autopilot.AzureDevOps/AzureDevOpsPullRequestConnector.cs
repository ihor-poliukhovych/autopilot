using System.Globalization;
using Autopilot.Core.PullRequests;

namespace Autopilot.AzureDevOps;

/// <summary>
/// Pull requests on Azure DevOps for the tracker-neutral connector (ADR 0206). It only calls
/// <see cref="IAzureDevOpsPullRequests"/>: a draft is opened or the open one reused, and a review is one thread with the
/// summary and one thread per finding on its file and line. Every thread carries a marker with its key, so a repeated
/// call posts nothing twice. It never votes.
/// </summary>
public sealed class AzureDevOpsPullRequestConnector(IAzureDevOpsPullRequests pullRequests) : IPullRequestConnector
{
    public string Name => AzureDevOpsModule.TypeName;

    public async Task<OpenedPullRequest> OpenDraftAsync(PullRequestDraft draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (PullRequestTextGuard.Refusal(("title", draft.Title), ("description", draft.Description)) is { } refusal)
        {
            throw new InvalidOperationException(refusal);
        }

        int? workItem = int.TryParse(draft.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;
        var result = await pullRequests.EnsureDraftAsync(
            new DraftPullRequestRequest(draft.SourceBranch, draft.TargetBranch, draft.Title, draft.Description, workItem), ct).ConfigureAwait(false);
        return new OpenedPullRequest(result.PullRequestId, result.WebUrl, result.Created);
    }

    public async Task<IReadOnlyList<string>> PostReviewAsync(PullRequestReview review, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (PullRequestTextGuard.RefusalOfReview(review) is { } refusal)
        {
            throw new InvalidOperationException(refusal);
        }

        var said = new List<string>
        {
            await pullRequests.PostThreadAsync(review.Number, review.Summary, "review:" + review.Key, ct).ConfigureAwait(false)
                ? "review summary added"
                : "review summary already posted",
        };

        var added = 0;
        for (var i = 0; i < review.Lines.Count; i++)
        {
            var line = review.Lines[i];
            var key = $"review:{review.Key}:{i.ToString(CultureInfo.InvariantCulture)}";
            if (await pullRequests.PostLineThreadAsync(review.Number, line.File, line.Line, "new", line.Text, key, ct).ConfigureAwait(false))
            {
                added++;
            }
        }

        if (review.Lines.Count > 0)
        {
            said.Add($"{added} of {review.Lines.Count} finding(s) added" + (added < review.Lines.Count ? ", the others were already posted" : string.Empty));
        }

        return said;
    }
}
