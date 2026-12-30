using System.Globalization;
using Autopilot.Core.PullRequests;

namespace Autopilot.AzureDevOps;

/// <summary>
/// Pull requests of the agent. The only things this class can do are open one, a draft unless publisher.draft is false
/// (or reuse the one already open for the branch, as it is) and change the title and description. It has no way to mark a pull request ready, vote,
/// set auto-complete or complete it: merging is always done by a person.
/// </summary>
public sealed class AzureDevOpsPullRequests(AzureDevOpsClient client, AzureDevOpsSettings settings) : IAzureDevOpsPullRequests
{
    public async Task<DraftPullRequestResult> EnsureDraftAsync(DraftPullRequestRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        PublishedText.Ensure("pull request title", request.Title);
        PublishedText.Ensure("pull request description", request.Description);
        var repository = await GetRepositoryAsync(ct).ConfigureAwait(false);
        var target = StripHeads(request.TargetBranch);
        var source = StripHeads(request.SourceBranch);

        var open = await client.FindActivePullRequestsAsync(repository.Id, source, target, ct).ConfigureAwait(false);
        if (open.FirstOrDefault() is { } existing)
        {
            return ToResult(existing, repository, created: false);
        }

        var created = await client.CreateDraftPullRequestAsync(
            repository.Id,
            new PullRequestCreate(source, target, request.Title, AzureDevOpsPublisher.Cut(request.Description), request.WorkItemId?.ToString(CultureInfo.InvariantCulture), settings.DraftPullRequests),
            ct).ConfigureAwait(false);
        return ToResult(created, repository, created: true);
    }

    public async Task<DraftPullRequestResult> UpdateDescriptionAsync(int pullRequestId, string description, string? title, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(description);
        PublishedText.Ensure("pull request description", description);
        PublishedText.Ensure("pull request title", title);
        var repository = await GetRepositoryAsync(ct).ConfigureAwait(false);
        var current = await client.GetPullRequestAsync(repository.Id, pullRequestId, ct).ConfigureAwait(false);
        if (!string.Equals(current.Status, "active", StringComparison.OrdinalIgnoreCase))
        {
            throw new AzureDevOpsException($"Pull request {pullRequestId} is {current.Status ?? "not open"}; only an open pull request is updated.", null);
        }

        var text = AzureDevOpsPublisher.Cut(description);
        if (string.Equals(current.Description, text, StringComparison.Ordinal) && (title is null || string.Equals(current.Title, title, StringComparison.Ordinal)))
        {
            return ToResult(current, repository, created: false);
        }

        var updated = await client.UpdatePullRequestTextAsync(repository.Id, pullRequestId, title, text, ct).ConfigureAwait(false);
        return ToResult(updated, repository, created: false);
    }

    public async Task<string?> GetStatusAsync(int pullRequestId, CancellationToken ct)
    {
        var repository = await GetRepositoryAsync(ct).ConfigureAwait(false);
        return (await client.GetPullRequestAsync(repository.Id, pullRequestId, ct).ConfigureAwait(false)).Status;
    }

    /// <summary>Marker that identifies a line thread of Autopilot; the key is the comment id.</summary>
    internal static string LineThreadMarker(string key) => $"<!-- autopilot:line-comment:{key} -->";

    public async Task<bool> PostLineThreadAsync(int pullRequestId, string filePath, int line, string side, string text, string key, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (side is not ("new" or "old"))
        {
            throw new ArgumentException("The side must be \"new\" or \"old\".", nameof(side));
        }

        PublishedText.Ensure("review comment file", filePath);
        PublishedText.Ensure("review comment", text);

        var repository = await GetRepositoryAsync(ct).ConfigureAwait(false);
        var marker = LineThreadMarker(key);
        var threads = await client.GetPullRequestThreadsAsync(repository.Id, pullRequestId, ct).ConfigureAwait(false);
        if (threads.Any(t => t.Comments.Any(c => c.Content?.Contains(marker, StringComparison.Ordinal) == true)))
        {
            return false;
        }

        // The text is encoded, so it can neither forge the marker nor inject markup into the thread.
        var content = System.Net.WebUtility.HtmlEncode(AzureDevOpsPublisher.Cut(text)) + "\n\n" + marker;
        await client.CreateLineThreadAsync(repository.Id, pullRequestId, filePath, line, side == "old", content, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Marker that identifies a thread of Autopilot that is tied to no file.</summary>
    internal static string ThreadMarker(string key) => $"<!-- autopilot:comment:{key} -->";

    public async Task<bool> PostThreadAsync(int pullRequestId, string text, string key, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        PublishedText.Ensure("review summary", text);
        var repository = await GetRepositoryAsync(ct).ConfigureAwait(false);
        var marker = ThreadMarker(key);
        var threads = await client.GetPullRequestThreadsAsync(repository.Id, pullRequestId, ct).ConfigureAwait(false);
        if (threads.Any(t => t.Comments.Any(c => c.Content?.Contains(marker, StringComparison.Ordinal) == true)))
        {
            return false;
        }

        // The text is encoded, so it can neither forge the marker nor inject markup into the thread.
        var content = System.Net.WebUtility.HtmlEncode(AzureDevOpsPublisher.Cut(text)) + "\n\n" + marker;
        await client.CreateThreadAsync(repository.Id, pullRequestId, content, ct).ConfigureAwait(false);
        return true;
    }

    private async Task<AdoRepository> GetRepositoryAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(settings.Repository))
        {
            throw new AzureDevOpsSettingsException(["Set \"repository\" to the name of the Git repository the agent pushes to, for example \"shop-api\"."]);
        }

        return await client.GetRepositoryAsync(settings.Repository, ct).ConfigureAwait(false);
    }

    private DraftPullRequestResult ToResult(AdoPullRequest pr, AdoRepository repository, bool created)
    {
        var url = pr.WebUrl;
        if (string.IsNullOrEmpty(url))
        {
            var repoWeb = repository.WebUrl
                ?? $"{client.OrganizationUrl.AbsoluteUri.TrimEnd('/')}/{Uri.EscapeDataString(settings.Project)}/_git/{Uri.EscapeDataString(repository.Name)}";
            url = repoWeb.TrimEnd('/') + "/pullrequest/" + pr.PullRequestId.ToString(CultureInfo.InvariantCulture);
        }

        return new DraftPullRequestResult(pr.PullRequestId, url, created, pr.IsDraft);
    }

    internal static string StripHeads(string branch) =>
        branch.StartsWith("refs/heads/", StringComparison.Ordinal) ? branch["refs/heads/".Length..] : branch;
}
