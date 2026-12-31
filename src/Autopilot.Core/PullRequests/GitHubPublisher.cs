using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Analysis;
using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Intake;
using Autopilot.Core.Local;
using Autopilot.Core.Process;

using Autopilot.Core.Git;

namespace Autopilot.Core.PullRequests;

/// <summary>The push or the pull request failed. The message is ours and never carries a token.</summary>
public sealed class GitHubPublishException(string message) : Exception(message);

/// <summary>
/// Publishes a passed change to GitHub (ADR 0197): pushes the task branch (never forced, no hooks) and opens one pull request
/// into the base branch with <c>gh</c>, the title and body of <c>PULL_REQUEST.md</c>. A draft unless <c>publisher.draft</c> is
/// false. A task from a GitHub issue gets a <c>Closes</c> line. When the branch already has an open pull request, its title and
/// body are updated instead. It never approves or merges a pull request itself. Only with <c>publisher.autoMerge</c> on (off by
/// default, ADR 0235) does it mark a change without risk paths ready and set GitHub auto-merge; GitHub does the merge after the checks.
/// Every command is run through the process runner with its arguments as a list; no token is read or stored.
/// </summary>
public sealed partial class GitHubPublisher : IPublisher
{
    /// <summary>The longest body GitHub takes is 65536 characters; longer text is cut with a note.</summary>
    public const int MaxBodyLength = 60000;

    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan GhTimeout = TimeSpan.FromMinutes(2);

    private readonly string _projectRoot;
    private readonly string _remote;
    private readonly string _baseBranch;
    private readonly string _branchPrefix;
    private readonly bool _draft;
    private readonly Func<string, string?>? _externalIdOf;
    private readonly GhProcessRun _run;
    private readonly AutoMergeOptions _autoMerge;
    private readonly Autopilot.Core.Pool.PushedHeadStore? _pushed;

    /// <param name="autoMerge">The opt-in auto-merge rules (ADR 0235). Null: off, and no <c>gh pr ready</c> or <c>gh pr merge</c> is ever run.</param>
    /// <param name="externalIdOf">The external id of a task (<c>github:owner/name#N</c>) by work item id. Null: only the link of the work item is read.</param>
    /// <param name="run">The process runner. Null: the real one (tests give a fake, so no test starts git or gh).</param>
    public GitHubPublisher(string projectRoot, string remote, string baseBranch, string branchPrefix, bool draft,
        Func<string, string?>? externalIdOf = null, GhProcessRun? run = null, AutoMergeOptions? autoMerge = null, Autopilot.Core.Pool.PushedHeadStore? pushed = null)
    {
        _pushed = pushed;
        _autoMerge = autoMerge ?? AutoMergeOptions.Off;
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(remote);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseBranch);
        ArgumentException.ThrowIfNullOrWhiteSpace(branchPrefix);
        _projectRoot = projectRoot;
        _remote = remote;
        _baseBranch = baseBranch.StartsWith("refs/heads/", StringComparison.Ordinal) ? baseBranch["refs/heads/".Length..] : baseBranch;
        _branchPrefix = branchPrefix;
        _draft = draft;
        _externalIdOf = externalIdOf;
        _run = run ?? ProcessRunner.RunAsync;
    }

    /// <summary>True when <paramref name="module"/> selects the GitHub publisher.</summary>
    public static bool IsSelected(ModuleConfig module) =>
        module is not null && string.Equals(module.Type, TypeName, StringComparison.OrdinalIgnoreCase);

    /// <summary>The value of <c>modules.publisher.type</c> that selects this publisher.</summary>
    public const string TypeName = "github";

    public async Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            if (request.Decision.Outcome != GateOutcome.Passed)
            {
                throw new GitHubPublishException("Refusing to open a pull request: the merge gate did not pass this change.");
            }

            EnsureAgentBranch(request.BranchName);
            var repository = await RepositoryAsync(ct).ConfigureAwait(false);

            // ADR 0325: the text is checked before the push, so a refused text leaves nothing on the remote.
            var title = Title(request);
            var body = Body(request, repository);
            EnsureNeutral(title, body);

            var branch = await ResolveBranchAsync(request.BranchName, ct).ConfigureAwait(false);
            await SwitchOffAutoMergeAsync(repository, branch, ct).ConfigureAwait(false);
            var judged = await PushAsync(branch, request.WorkItem.Id, ct).ConfigureAwait(false);

            var (url, opened) = await EnsurePullRequestAsync(repository, branch, title, body, ct).ConfigureAwait(false);
            string? closeError = null;
            if (opened)
            {
                closeError = await CloseSupersededAsync(repository, branch, url, ct).ConfigureAwait(false);
            }

            var autoMerge = _autoMerge.Enabled ? await AutoMergeAsync(request, branch, url, body, judged, ct).ConfigureAwait(false) : null;
            return new PublishResult(true, url, closeError, string.Equals(branch, request.BranchName, StringComparison.Ordinal) ? null : branch, autoMerge);
        }
        catch (GitHubPublishException ex)
        {
            return new PublishResult(false, string.Empty, ex.Message);
        }
        catch (PublishedTextRefusedException ex)
        {
            return new PublishResult(false, string.Empty, ex.Message, Refused: true);
        }
    }

    /// <summary>Refuses a title or body that holds a secret (ADR 0325). Also called where the text is handed to gh.</summary>
    private static void EnsureNeutral(string title, string body)
    {
        PublishedText.Ensure("pull request title", title);
        PublishedText.Ensure("pull request body", body);
    }

    /// <summary>
    /// Before new commits are pushed, also with <c>publisher.autoMerge</c> off (owner decision of 2026-12-28, ADR 0288), switches
    /// auto-merge off on every open pull request of the branch that has it on; pull requests from forks are skipped. The new decision
    /// is made afterwards and may be "not auto-merged". Only an explicit null means off: when the lookup fails or cannot be read,
    /// or a switch-off fails, nothing is pushed.
    /// </summary>
    private async Task SwitchOffAutoMergeAsync(string repository, string branch, CancellationToken ct)
    {
        var list = await GhAsync(BranchListArguments(repository, branch), ct).ConfigureAwait(false);
        if (!list.Succeeded)
        {
            throw new GitHubPublishException($"Nothing was pushed: it is not known whether auto-merge is on for the pull request of '{branch}'. {GhFailure("pr list", list)}");
        }

        var prs = ParseBranchPullRequests(list.StandardOutput, emptyIsList: false)
            ?? throw new GitHubPublishException($"Nothing was pushed: the answer of gh pr list for '{branch}' could not be read, so it is not known whether auto-merge is on.");
        foreach (var pr in prs.Where(p => p.AutoMergeOn))
        {
            var target = pr.Number.ToString(CultureInfo.InvariantCulture);
            var off = await GhAsync(["pr", "merge", target, "--repo", repository, "--disable-auto"], ct).ConfigureAwait(false);
            if (!off.Succeeded)
            {
                throw new GitHubPublishException($"Nothing was pushed: auto-merge of pull request #{target} could not be switched off. {GhFailure("pr merge --disable-auto", off)}");
            }
        }
    }

    /// <summary>The lookup of the open pull requests of a branch. Forks with the same branch name are skipped afterwards, so the limit is wide.</summary>
    private static string[] BranchListArguments(string repository, string branch) =>
        ["pr", "list", "--repo", repository, "--head", branch, "--state", "open", "--json", "number,url,autoMergeRequest,isCrossRepository", "--limit", "100"];

    private sealed record BranchPullRequest(int Number, string Url, bool AutoMergeOn);

    /// <summary>
    /// Reads the answer of the branch lookup; pull requests from forks are skipped. Null when it cannot be read: not an array, an item
    /// that is not an object, a number that is not a positive number, or an <c>autoMergeRequest</c> that is neither null nor an object.
    /// Only an explicit JSON null means auto-merge is off.
    /// </summary>
    private static List<BranchPullRequest>? ParseBranchPullRequests(string json, bool emptyIsList)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return emptyIsList ? [] : null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var result = new List<BranchPullRequest>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                if (item.TryGetProperty("isCrossRepository", out var cross) && cross.ValueKind == JsonValueKind.True)
                {
                    continue;
                }

                if (!item.TryGetProperty("autoMergeRequest", out var amr) || amr.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object)
                    || !item.TryGetProperty("number", out var n) || n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out var number) || number <= 0)
                {
                    return null;
                }

                var url = item.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() ?? string.Empty : string.Empty;
                result.Add(new BranchPullRequest(number, url, amr.ValueKind == JsonValueKind.Object));
            }

            return result;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Opt-in auto-merge (ADR 0235). A change with a risk path, held assertion changes or a leak match stays as it is, with the reason.
    /// Otherwise the pull request is marked ready and GitHub auto-merge is set (squash, delete branch): GitHub merges it only after
    /// the checks the repository requires pass, and a failed check keeps it open. A gh failure leaves the pull request and says so.
    /// </summary>
    private async Task<AutoMergeDecision> AutoMergeAsync(PublishRequest request, string branch, string url, string body, string judged, CancellationToken ct)
    {
        // ADR 0341: the branch may have moved between the gate and the push.
        if (string.IsNullOrWhiteSpace(request.HeadCommit) || !string.Equals(request.HeadCommit, judged, StringComparison.OrdinalIgnoreCase))
        {
            return new AutoMergeDecision(false, string.IsNullOrWhiteSpace(request.HeadCommit)
                ? "not auto-merged: the commit the gate judged is not known, a person reviews it"
                : $"not auto-merged: the gate judged commit {CommitId.Short(request.HeadCommit, 12)}, but the pushed head is {CommitId.Short(judged, 12)}; a person reviews it");
        }

        var commits = await GitAsync(["log", "--format=%B", $"{_remote}/{_baseBranch}..refs/heads/{branch}"], ct).ConfigureAwait(false);
        if (!commits.Succeeded)
        {
            commits = await GitAsync(["log", "--format=%B", $"refs/heads/{_baseBranch}..refs/heads/{branch}"], ct).ConfigureAwait(false);
        }

        if (!commits.Succeeded)
        {
            return new AutoMergeDecision(false, "not auto-merged: the commit messages could not be read for the leak check");
        }

        if (AutoMergeRules.WhyNotRated(_autoMerge, request.WorkItem.Id, request.Diff, request.ChangedPaths, body, commits.StandardOutput, request.Evidence.Review?.ShippingRisk, request.Evidence.SecondOpinionNotRun, request.Evidence.Review?.ContradictsPerson,
                AutoMergeRules.PersonHold(request.Decision)?.Message) is { } why)
        {
            return new AutoMergeDecision(false, why);
        }

        var ready = await GhAsync(["pr", "ready", url], ct).ConfigureAwait(false);
        if (!ready.Succeeded)
        {
            return new AutoMergeDecision(false, $"not auto-merged: {GhFailure("pr ready", ready)}");
        }

        // ADR 0289: the call names the commit the decision was made for; gh refuses it when the head has moved since.
        var merge = await GhAsync(["pr", "merge", url, "--auto", "--squash", "--delete-branch", "--match-head-commit", judged], ct).ConfigureAwait(false);
        if (merge.Succeeded)
        {
            return new AutoMergeDecision(true, $"auto-merge on for commit {CommitId.Short(judged, 12)}: no risk path, no held assertion changes, shipping risk rated low, leak check clean; GitHub merges it when its checks pass", judged);
        }

        if (merge.TimedOut)
        {
            // GitHub may have accepted the call: store "on" with the judged commit so the guard still watches the pull request.
            // The guard switches it off when its head is not the judged one, and stores off when none has auto-merge on after a while.
            return new AutoMergeDecision(true, $"auto-merge may be on for commit {CommitId.Short(judged, 12)}: gh pr merge did not answer in time, so the guard watches the pull request", judged, Unconfirmed: true);
        }

        var failure = GhFailure("pr merge", merge);
        // What GitHub answers when the expected head is not the head; other errors may mention a head too.
        var moved = (merge.StandardError + " " + merge.StandardOutput).Contains("Head branch was modified", StringComparison.OrdinalIgnoreCase);
        return new AutoMergeDecision(false, moved
            ? $"not auto-merged: the head of the pull request moved away from the judged commit {CommitId.Short(judged, 12)}; the change is judged again at its next publish. {failure}"
            : $"not auto-merged: {failure}", judged);
    }


    /// <summary>
    /// Publishes a draft that was made earlier by the local publisher: pushes the branch and opens one pull request from the
    /// stored <c>PULL_REQUEST.md</c> text. A branch that already has a pull request is left as it is (nothing is edited). The caller
    /// has checked that the gate passed; <paramref name="title"/> is already fitted to the repository's title rule.
    /// </summary>
    public async Task<PublishResult> PublishDraftAsync(WorkItem item, string branch, string title, string pullRequestMarkdown, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        try
        {
            EnsureAgentBranch(branch);
            var repository = await RepositoryAsync(ct).ConfigureAwait(false);
            var body = BodyOf(pullRequestMarkdown, item, repository);
            EnsureNeutral(title, body);
            var resolved = await ResolveBranchAsync(branch, ct).ConfigureAwait(false);
            await SwitchOffAutoMergeAsync(repository, resolved, ct).ConfigureAwait(false);
            await PushAsync(resolved, item.Id, ct).ConfigureAwait(false);
            var (url, opened) = await EnsurePullRequestAsync(repository, resolved, title, body, ct, updateExisting: false).ConfigureAwait(false);
            string? closeError = opened ? await CloseSupersededAsync(repository, resolved, url, ct).ConfigureAwait(false) : null;
            return new PublishResult(true, url, closeError,string.Equals(resolved, branch, StringComparison.Ordinal) ? null : resolved);
        }
        catch (GitHubPublishException ex)
        {
            return new PublishResult(false, string.Empty, ex.Message);
        }
        catch (PublishedTextRefusedException ex)
        {
            return new PublishResult(false, string.Empty, ex.Message, Refused: true);
        }
    }

    /// <summary>The pull request title: the commit subject when the request has one, else the task title, on one line.</summary>
    public static string Title(PublishRequest request)
    {
        var text = string.IsNullOrWhiteSpace(request.Title) ? request.WorkItem.Title : request.Title;
        var single = string.Join(' ', (text ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return single.Length == 0 ? "change" : single;
    }

    /// <summary>
    /// The body: the markdown of <c>PULL_REQUEST.md</c> without its first line (the title) and without the pointer to the local patch
    /// file, then the <c>Closes</c> line of a task from a GitHub issue.
    /// </summary>
    public string Body(PublishRequest request, string repository)
    {
        return BodyOf(LocalPublisher.PullRequestText(request), request.WorkItem, repository);
    }

    private string BodyOf(string markdown, WorkItem item, string repository)
    {
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        if (lines.Count > 0 && lines[0].StartsWith("# ", StringComparison.Ordinal))
        {
            lines.RemoveAt(0);
        }

        var text = string.Join('\n', lines.Where(l => !l.StartsWith("- Patch: ", StringComparison.Ordinal))).Trim();
        if (text.Length > MaxBodyLength)
        {
            const string note = "\n\n(Cut to fit the pull request body limit; the full text is in the local run folder.)";
            text = text[..(MaxBodyLength - note.Length)] + note;
        }

        return ClosesLine(item, repository) is { } closes ? $"{closes}\n\n{text}" : text;
    }

    private string? ClosesLine(WorkItem item, string repository)
    {
        if (TryParseIssue(_externalIdOf?.Invoke(item.Id), out var issueRepository, out var number)
            || TryParseIssueLink(item.Url, out issueRepository, out number))
        {
            var reference = string.Equals(issueRepository, repository, StringComparison.OrdinalIgnoreCase)
                ? "#" + number.ToString(CultureInfo.InvariantCulture)
                : $"{issueRepository}#{number.ToString(CultureInfo.InvariantCulture)}";
            return "Closes " + reference;
        }

        return null;
    }

    /// <summary><c>github:owner/name#N</c>, the external id of a task imported from a GitHub issue.</summary>
    internal static bool TryParseIssue(string? externalId, out string repository, out int number)
    {
        repository = string.Empty;
        number = 0;
        const string prefix = "github:";
        if (externalId is null || !externalId.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var hash = externalId.LastIndexOf('#');
        if (hash <= prefix.Length)
        {
            return false;
        }

        repository = externalId[prefix.Length..hash];
        return GithubIntakeConfig.IsRepository(repository)
            && int.TryParse(externalId[(hash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0;
    }

    private static bool TryParseIssueLink(string? url, out string repository, out int number)
    {
        repository = string.Empty;
        number = 0;
        var match = url is null ? null : IssueLink().Match(url);
        if (match is not { Success: true })
        {
            return false;
        }

        repository = match.Groups["repo"].Value;
        return GithubIntakeConfig.IsRepository(repository)
            && int.TryParse(match.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0;
    }

    [GeneratedRegex(@"^https://github\.com/(?<repo>[^/\s]+/[^/\s]+)/issues/(?<n>\d+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex IssueLink();

    private async Task<string> RepositoryAsync(CancellationToken ct)
    {
        if (_remote.StartsWith('-') || _remote.Contains(':', StringComparison.Ordinal))
        {
            throw new GitHubPublishException($"Refusing to push to '{_remote}': it is not a remote name.");
        }

        var url = await GitAsync(["remote", "get-url", _remote], ct).ConfigureAwait(false);
        if (!url.Succeeded)
        {
            throw new GitHubPublishException($"The git remote '{_remote}' does not exist. Add it (git remote add {_remote} <repository URL>) or set \"remote\" in the settings.");
        }

        var info = RemoteUrl.Parse(_remote, url.StandardOutput.Trim());
        var repository = $"{info.Project}/{info.Repository}";
        if (info.Kind != RemoteUrl.GitHub || !GithubIntakeConfig.IsRepository(repository))
        {
            throw new GitHubPublishException($"The git remote '{_remote}' is not a GitHub repository, so the github publisher cannot open a pull request there.");
        }

        return repository;
    }

    /// <summary>The name to publish under: the same unless the remote has that branch with commits ours lacks (then a free <c>-attempt-N</c> name; the local branch is renamed to match). Nothing on the remote changes.</summary>
    private async Task<string> ResolveBranchAsync(string branch, CancellationToken ct)
    {
        var heads = await ListRemoteHeadsAsync(branch, ct).ConfigureAwait(false);
        if (!heads.TryGetValue(branch, out var remoteCommit))
        {
            return branch;
        }

        var known = await GitAsync(["cat-file", "-e", remoteCommit + "^{commit}"], ct).ConfigureAwait(false);
        if (known.Succeeded && (await GitAsync(["merge-base", "--is-ancestor", remoteCommit, "refs/heads/" + branch], ct).ConfigureAwait(false)).Succeeded)
        {
            return branch;
        }

        for (var attempt = 1; ; attempt++)
        {
            var candidate = $"{branch}-attempt-{attempt.ToString(CultureInfo.InvariantCulture)}";
            if (heads.ContainsKey(candidate)
                || (await GitAsync(["show-ref", "--verify", "--quiet", "refs/heads/" + candidate], ct).ConfigureAwait(false)).Succeeded)
            {
                continue;
            }

            EnsureAgentBranch(candidate);
            var rename = await GitAsync(["branch", "-m", branch, candidate], ct).ConfigureAwait(false);
            if (!rename.Succeeded)
            {
                throw new GitHubPublishException($"The remote already has '{branch}' with other commits, and renaming the local branch to '{candidate}' failed: {FirstLine(rename.StandardError)}");
            }

            return candidate;
        }
    }

    private async Task<Dictionary<string, string>> ListRemoteHeadsAsync(string branch, CancellationToken ct)
    {
        var list = await GitAsync(["ls-remote", "--heads", _remote, $"refs/heads/{branch}", $"refs/heads/{branch}-attempt-*"], ct).ConfigureAwait(false);
        if (!list.Succeeded)
        {
            throw new GitHubPublishException($"git could not list the branches of '{_remote}' (exit code {list.ExitCode.ToString(CultureInfo.InvariantCulture)}), so it is not known whether the task branch is free. {FirstLine(list.StandardError)}".Trim());
        }

        var heads = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in list.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('\t', 2);
            if (parts.Length == 2 && parts[1].StartsWith("refs/heads/", StringComparison.Ordinal))
            {
                heads[parts[1]["refs/heads/".Length..]] = parts[0];
            }
        }

        return heads;
    }

    /// <summary>Pushes the branch and returns the commit that was pushed (the one the auto-merge decision is made for).</summary>
    private async Task<string> PushAsync(string branch, string workItemId, CancellationToken ct)
    {
        var exists = await GitAsync(["rev-parse", "--verify", "--quiet", "refs/heads/" + branch], ct).ConfigureAwait(false);
        if (!exists.Succeeded)
        {
            throw new GitHubPublishException($"The branch '{branch}' does not exist in {_projectRoot}, so there is nothing to push.");
        }

        var pushedHead = exists.StandardOutput.Trim();

        var push = await GitAsync(["push", "--no-verify", "--porcelain", _remote, $"refs/heads/{branch}:refs/heads/{branch}"], ct).ConfigureAwait(false);
        if (!push.Succeeded)
        {
            throw new GitHubPublishException(
                $"git push of '{branch}' to '{_remote}' failed (exit code {push.ExitCode.ToString(CultureInfo.InvariantCulture)}). "
                + "Check that you can push to the repository (gh auth setup-git sets git up with your gh sign-in) and that the branch does not already exist with other commits."
                + (FirstLine(push.StandardError) is { Length: > 0 } said ? " git said: " + said : string.Empty));
        }

        // ADR 0269: the pushed commit is the pool's own; a later head on the branch that is not recorded is a person's.
        if (_pushed is not null && pushedHead.Length > 0)
        {
            _pushed.Record(workItemId, branch, pushedHead, TimeProvider.System.GetUtcNow());
        }

        return pushedHead;
    }

    /// <summary>Updates the open pull request of the branch, or opens one. Returns its address.</summary>
    private async Task<(string Url, bool Opened)> EnsurePullRequestAsync(string repository, string branch, string title, string body, CancellationToken ct, bool updateExisting = true)
    {
        EnsureNeutral(title, body); // the last check, right where the text goes into gh's arguments and the body file
        var list = await GhAsync(BranchListArguments(repository, branch), ct).ConfigureAwait(false);
        if (!list.Succeeded)
        {
            throw new GitHubPublishException($"The branch '{branch}' was pushed, but gh could not look for its pull request. {GhFailure("pr list", list)}");
        }

        var existing = (ParseBranchPullRequests(list.StandardOutput, emptyIsList: true)
            ?? throw new GitHubPublishException("gh pr list gave an answer that could not be read, so it is not known whether the branch already has a pull request.")).FirstOrDefault();
        int? existingNumber = existing?.Number;
        var existingUrl = existing?.Url ?? string.Empty;
        if (!updateExisting && existingNumber is not null)
        {
            return (existingUrl, false);
        }

        var folder = Path.Combine(Path.GetTempPath(), "autopilot-pr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            // The body travels in a file: a long text does not fit on a Windows command line.
            var bodyFile = Path.Combine(folder, "body.md");
            await File.WriteAllTextAsync(bodyFile, body, new UTF8Encoding(false), ct).ConfigureAwait(false);
            if (existingNumber is { } number)
            {
                var edit = await GhAsync(["pr", "edit", number.ToString(CultureInfo.InvariantCulture), "--repo", repository, "--title", title, "--body-file", bodyFile], ct).ConfigureAwait(false);
                return edit.Succeeded
                    ? (existingUrl, false)
                    : throw new GitHubPublishException($"The branch '{branch}' was pushed, but gh could not update its pull request #{number.ToString(CultureInfo.InvariantCulture)}. {GhFailure("pr edit", edit)}");
            }

            string[] draft = _draft ? ["--draft"] : [];
            var create = await GhAsync(["pr", "create", .. draft, "--repo", repository, "--base", _baseBranch, "--head", branch, "--title", title, "--body-file", bodyFile], ct).ConfigureAwait(false);
            if (!create.Succeeded)
            {
                throw new GitHubPublishException($"The branch '{branch}' was pushed, but gh could not open the pull request. {GhFailure("pr create", create)}");
            }

            return (create.StandardOutput.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                ?? create.StandardOutput.Trim(), true);
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A temp file that stays is not worth failing a publish for.
            }
        }
    }

    /// <summary>
    /// A task has at most one open pull request: closes every other open one whose head is a branch of the same task
    /// (<c>prefix+id</c> or <c>prefix+id-attempt-N</c>) with a comment that links the new one. Returns an error text
    /// (the new pull request is open) or null.
    /// </summary>
    private async Task<string?> CloseSupersededAsync(string repository, string branch, string newUrl, CancellationToken ct)
    {
        var taskBranch = TaskBranchOf(branch);
        var list = await GhAsync(["pr", "list", "--repo", repository, "--state", "open", "--json", "number,url,headRefName,isCrossRepository", "--limit", "1000"], ct).ConfigureAwait(false);
        if (!list.Succeeded)
        {
            return $"The new pull request {newUrl} was opened, but gh could not list the other open pull requests of the task, so none was closed. {GhFailure("pr list", list)}";
        }

        var failures = new List<string>();
        foreach (var (number, head) in ReadHeads(list.StandardOutput))
        {
            if (string.Equals(head, branch, StringComparison.Ordinal) || !IsBranchOfTask(head, taskBranch))
            {
                continue;
            }

            var n = number.ToString(CultureInfo.InvariantCulture);
            var close = await GhAsync(["pr", "close", n, "--repo", repository, "--comment", $"Superseded by {newUrl}. The task was published again; this pull request is closed so the task has one open pull request."], ct).ConfigureAwait(false);
            if (!close.Succeeded)
            {
                failures.Add($"#{n}: {GhFailure("pr close", close)}");
            }
        }

        return failures.Count == 0
            ? null
            : $"The new pull request {newUrl} was opened, but the gh pr close step failed for an earlier pull request of the task. " + string.Join(' ', failures);
    }

    private string TaskBranchOf(string branch)
    {
        // Cut at the first "-attempt-" after the prefix, so a renamed nested branch maps to the task itself.
        var at = branch.IndexOf("-attempt-", _branchPrefix.Length, StringComparison.Ordinal);
        return at > 0 ? branch[..at] : branch;
    }

    private static bool IsBranchOfTask(string head, string taskBranch)
    {
        if (string.Equals(head, taskBranch, StringComparison.Ordinal))
        {
            return true;
        }

        var prefix = taskBranch + "-attempt-";
        return head.StartsWith(prefix, StringComparison.Ordinal) && head.Length > prefix.Length && char.IsAsciiDigit(head[prefix.Length]);
    }

    private static List<(int Number, string Head)> ReadHeads(string json)
    {
        var result = new List<(int, string)>();
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object && !(item.TryGetProperty("isCrossRepository", out var cross) && cross.ValueKind == JsonValueKind.True)
                        && item.TryGetProperty("number", out var n) && n.TryGetInt32(out var number)
                        && item.TryGetProperty("headRefName", out var h) && h.ValueKind == JsonValueKind.String)
                    {
                        result.Add((number, h.GetString() ?? string.Empty));
                    }
                }
            }
        }
        catch (JsonException)
        {
            // An unreadable list closes nothing.
        }

        return result;
    }

    /// <summary>Refuses anything that is not a plain branch name under the agent prefix.</summary>
    private void EnsureAgentBranch(string branch)
    {
        if (string.IsNullOrWhiteSpace(branch) || !branch.StartsWith(_branchPrefix, StringComparison.Ordinal) || branch.Length == _branchPrefix.Length)
        {
            throw new GitHubPublishException($"Refusing to push '{branch}': only agent branches starting with '{_branchPrefix}' can be pushed.");
        }

        var safe = branch.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.')
            && !branch.Contains("..", StringComparison.Ordinal)
            && !branch.Contains("//", StringComparison.Ordinal)
            && !branch.EndsWith('/')
            && !branch.EndsWith(".lock", StringComparison.Ordinal)
            && !branch.StartsWith('-');
        if (!safe)
        {
            throw new GitHubPublishException($"Refusing to push '{branch}': the branch name has characters that are not allowed.");
        }
    }

    // Hooks and core.fsmonitor are off for every git call here, the push and the branch rename included (ADR 0327):
    // --no-verify does not stop the reference-transaction hook.
    private Task<ProcessResult> GitAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var environment = new Dictionary<string, string?> { ["GIT_TERMINAL_PROMPT"] = "0", ["GCM_INTERACTIVE"] = "never", ["LC_ALL"] = "C" };
        Autopilot.Core.Git.GitHooks.Configure(environment, hooksOff: true);
        return _run("git", arguments, _projectRoot, GitTimeout, environment, ct);
    }

    private Task<ProcessResult> GhAsync(IReadOnlyList<string> arguments, CancellationToken ct) =>
        _run("gh", arguments, _projectRoot, GhTimeout,
            new Dictionary<string, string?> { ["GH_PROMPT_DISABLED"] = "1", ["NO_COLOR"] = "1" }, ct);

    private static string GhFailure(string verb, ProcessResult result) =>
        result.TimedOut ? $"gh {verb} did not answer in time."
            : result.ExitCode == -1 && result.StandardError.StartsWith("Could not start", StringComparison.Ordinal) ? "The gh CLI could not be started; install it from https://cli.github.com and run gh auth login."
            : $"gh {verb} failed (exit code {result.ExitCode.ToString(CultureInfo.InvariantCulture)})." + (FirstLine(result.StandardError) is { Length: > 0 } said ? " gh said: " + said : string.Empty);

    private static string FirstLine(string text) =>
        (text ?? string.Empty).Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? string.Empty;
}
