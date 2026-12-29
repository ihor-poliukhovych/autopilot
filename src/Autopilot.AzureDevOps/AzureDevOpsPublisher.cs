using System.Globalization;
using Autopilot.Core;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.PullRequests;

namespace Autopilot.AzureDevOps;

/// <summary>
/// Publishes a passed change as a pull request: pushes the agent branch (never forced) and
/// opens a PR linked to the work item, a draft unless publisher.draft is false. It never sets auto-complete, never votes and never
/// completes the PR; a person reviews and merges it.
/// </summary>
public sealed class AzureDevOpsPublisher : IPublisher
{
    public const string TitlePrefix = "[autopilot] ";

    /// <summary>Longest description the publisher sends; longer text is cut with a note.</summary>
    public const int MaxDescriptionLength = 4000;

    private readonly AzureDevOpsClient _client;
    private readonly AzureDevOpsSettings _settings;
    private readonly string _projectRoot;
    private readonly string _baseBranch;
    private readonly string _branchPrefix;
    private readonly IGitPusher _pusher;
    private readonly Func<PublishRequest, string> _description;

    public AzureDevOpsPublisher(
        AzureDevOpsClient client,
        AzureDevOpsSettings settings,
        string projectRoot,
        string baseBranch,
        string branchPrefix,
        IGitPusher? pusher = null,
        Func<PublishRequest, string>? description = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseBranch);
        ArgumentException.ThrowIfNullOrWhiteSpace(branchPrefix);
        if (string.IsNullOrWhiteSpace(settings.Repository))
        {
            throw new AzureDevOpsSettingsException(["Set \"repository\" to the name of the Git repository the agent pushes to, for example \"shop-api\"."]);
        }

        _client = client;
        _settings = settings;
        _projectRoot = projectRoot;
        _baseBranch = baseBranch;
        _branchPrefix = branchPrefix;
        _pusher = pusher ?? new GitPusher(settings.OrganizationUrl);
        _description = description ?? DefaultDescription;
    }

    public async Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            if (request.Decision.Outcome != GateOutcome.Passed)
            {
                throw new AzureDevOpsPublishException("Refusing to open a pull request: the merge gate did not pass this change.");
            }

            GitPusher.EnsureAgentBranch(request.BranchName, _branchPrefix);

            // ADR 0323: the text is checked before the push; the pull request class and the client check it again where it is sent.
            var title = request.Title ?? Title(request.WorkItem.Title);
            var description = _description(request);
            PublishedText.Ensure("pull request title", title);
            PublishedText.Ensure("pull request description", description);

            var repository = await _client.GetRepositoryAsync(_settings.Repository!, ct).ConfigureAwait(false);
            var credential = await _client.GetCredentialAsync(ct).ConfigureAwait(false);

            // An earlier attempt may have left the task branch on the remote with other commits: never force it, use a free name.
            var branch = await _pusher.ResolveBranchAsync(_projectRoot, _settings.Remote, request.BranchName, _branchPrefix, credential, ct).ConfigureAwait(false);
            await _pusher.PushAsync(_projectRoot, _settings.Remote, branch, _branchPrefix, credential, ct).ConfigureAwait(false);

            var pr = await new AzureDevOpsPullRequests(_client, _settings).EnsureDraftAsync(
                new DraftPullRequestRequest(
                    branch,
                    StripHeads(_baseBranch),
                    title,
                    description,
                    int.TryParse(request.WorkItem.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var workItemId) ? workItemId : null),
                ct).ConfigureAwait(false);

            return new PublishResult(true, pr.WebUrl, null, string.Equals(branch, request.BranchName, StringComparison.Ordinal) ? null : branch);
        }
        catch (PublishedTextRefusedException ex)
        {
            return new PublishResult(false, string.Empty, ex.Message, Refused: true);
        }
        catch (Exception ex) when (ex is AzureDevOpsException or AzureDevOpsAuthException or AzureDevOpsPublishException)
        {
            return new PublishResult(false, string.Empty, ex.Message);
        }
    }

    public static string Title(string workItemTitle)
    {
        var single = string.Join(' ', (workItemTitle ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return TitlePrefix + (single.Length == 0 ? "change" : single);
    }

    /// <summary>The same markdown as the local PULL_REQUEST.md, without the pointer to the local patch file.</summary>
    public static string DefaultDescription(PublishRequest request)
    {
        var text = LocalPublisher.PullRequestText(request);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Where(l => !l.StartsWith("- Patch: ", StringComparison.Ordinal));
        return string.Join('\n', lines);
    }

    internal static string Cut(string description)
    {
        const string note = "\n\n(Cut to fit the pull request description limit; the full text is in the local run folder.)";
        return description.Length <= MaxDescriptionLength
            ? description
            : description[..(MaxDescriptionLength - note.Length)] + note;
    }

    private static string StripHeads(string branch) =>
        branch.StartsWith("refs/heads/", StringComparison.Ordinal) ? branch["refs/heads/".Length..] : branch;
}
