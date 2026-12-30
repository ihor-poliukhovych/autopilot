using System.Globalization;
using System.Text.Json;
using Autopilot.Core.Git;
using Autopilot.Core.Process;

namespace Autopilot.Core.Tasks;

/// <summary>One pull request into the base branch, as the released check needs it.</summary>
/// <param name="Title">The title; the pool's pull requests start with <c>#&lt;task number&gt; </c> in the <c>id-conventional</c> style.</param>
/// <param name="Url">The address of the pull request: the evidence.</param>
/// <param name="State"><c>OPEN</c>, <c>MERGED</c> or <c>CLOSED</c>.</param>
/// <param name="MergeCommit">The commit the merge made on the base branch, when the host reports it.</param>
/// <param name="Head">The head branch, when the host reports it.</param>
/// <param name="MergedAt">When it was merged, when the host reports it.</param>
/// <param name="FromFork">The head branch is in another repository, so its name says nothing about this project's tasks.</param>
public sealed record TaskPullRequest(string Title, string Url, string State, string? MergeCommit = null, string? Head = null,
    DateTimeOffset? MergedAt = null, bool FromFork = false, string? Mergeable = null, string? HeadSha = null,
    IReadOnlyList<TaskPullRequestCheck>? Checks = null, bool AutoMergeOn = false)
{
    /// <summary>The checks of the head commit that finished red. Pending, skipped, cancelled and green checks are not in it.</summary>
    public IReadOnlyList<TaskPullRequestCheck> FailedChecks => (Checks ?? []).Where(c => c.IsFailed).ToList();

    /// <summary>GitHub reports the pull request as <c>CONFLICTING</c> with its base. <c>MERGEABLE</c>, <c>UNKNOWN</c> and a missing value are not.</summary>
    public bool IsConflicting => string.Equals(Mergeable, "CONFLICTING", StringComparison.OrdinalIgnoreCase);

    public bool IsOpen => string.Equals(State, "OPEN", StringComparison.OrdinalIgnoreCase);

    public bool IsMerged => string.Equals(State, "MERGED", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the title starts with <c>#&lt;number&gt;</c> and a space: <c>#12 </c> is number 12, never 1 or 123.</summary>
    public bool IsFor(int taskNumber) =>
        Title.StartsWith($"#{taskNumber.ToString(CultureInfo.InvariantCulture)} ", StringComparison.Ordinal);
}

/// <summary>One check of a pull request head. <paramref name="Conclusion"/> is GitHub's conclusion or state, upper case; empty while it runs.</summary>
public sealed record TaskPullRequestCheck(string Name, string Conclusion, string? Url = null)
{
    public bool IsFailed => Conclusion is "FAILURE" or "TIMED_OUT" or "STARTUP_FAILURE" or "ERROR";
}

/// <summary>The pull requests into the base branch, or why they could not be listed.</summary>
public sealed record TaskPullRequestListing(IReadOnlyList<TaskPullRequest> PullRequests, string? Failure)
{
    public static TaskPullRequestListing Failed(string reason) => new([], reason);
}

/// <summary>Where the released check reads the pull requests of a project from (ADR 0121). One call lists them all.</summary>
public interface ITaskPullRequestSource
{
    /// <summary>The recent pull requests into <paramref name="baseBranch"/> in every state. Never throws for a missing tool or a network failure.</summary>
    Task<TaskPullRequestListing> ListAsync(string baseBranch, CancellationToken ct);

    /// <summary>
    /// Like <see cref="ListAsync(string, CancellationToken)"/>; with <paramref name="withChecks"/> false the checks, mergeable state and
    /// auto-merge request are not read (they are the bulk of the answer), so Checks is empty, Mergeable null and AutoMergeOn false.
    /// </summary>
    Task<TaskPullRequestListing> ListAsync(string baseBranch, bool withChecks, CancellationToken ct) => ListAsync(baseBranch, ct);

    /// <summary>The log lines of a failed check (failing test names and messages), or null when they cannot be read. Never throws.</summary>
    Task<string?> FailureLogAsync(TaskPullRequestCheck check, CancellationToken ct) => Task.FromResult<string?>(null);
}

/// <summary>
/// Lists pull requests with the GitHub command line: one <c>gh pr list --state all --base &lt;base&gt;</c> call for the whole
/// project, newest first. A missing <c>gh</c>, no network or an unreadable answer is a failed listing, not an exception.
/// </summary>
public sealed class GhTaskPullRequests(string repositoryFolder, Func<IReadOnlyList<string>, CancellationToken, Task<ProcessResult>>? run = null) : ITaskPullRequestSource
{
    /// <summary>How many recent pull requests one call reads.</summary>
    public const int Limit = 300;

    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<ProcessResult>> _run =
        run ?? ((args, ct) => ProcessRunner.RunAsync("gh", args, repositoryFolder, TimeSpan.FromSeconds(60), null, ct));

    public Task<TaskPullRequestListing> ListAsync(string baseBranch, CancellationToken ct) => ListAsync(baseBranch, true, ct);

    public async Task<TaskPullRequestListing> ListAsync(string baseBranch, bool withChecks, CancellationToken ct)
    {
        ProcessResult result;
        try
        {
            var fields = withChecks
                ? "title,url,state,mergeCommit,headRefName,mergedAt,isCrossRepository,mergeable,headRefOid,statusCheckRollup,autoMergeRequest"
                : "title,url,state,mergeCommit,headRefName,mergedAt,isCrossRepository,headRefOid";
            result = await _run(["pr", "list", "--state", "all", "--base", baseBranch, "--limit", Limit.ToString(CultureInfo.InvariantCulture),
                "--json", fields], ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return TaskPullRequestListing.Failed($"gh is not available ({ex.Message.Trim()})");
        }

        if (!result.Succeeded)
        {
            var reason = string.IsNullOrWhiteSpace(result.StandardError) ? $"exit {result.ExitCode}" : result.StandardError.Trim().Split('\n')[0].Trim();
            return TaskPullRequestListing.Failed($"gh pr list failed ({reason})");
        }

        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(result.StandardOutput) ? "[]" : result.StandardOutput);
            var list = new List<TaskPullRequest>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var merge = item.TryGetProperty("mergeCommit", out var mc) && mc.ValueKind == JsonValueKind.Object && mc.TryGetProperty("oid", out var oid)
                    ? oid.GetString() : null;
                var head = Text(item, "headRefName");
                DateTimeOffset? mergedAt = DateTimeOffset.TryParse(Text(item, "mergedAt"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;
                var fork = item.TryGetProperty("isCrossRepository", out var cross) && cross.ValueKind == JsonValueKind.True;
                list.Add(new TaskPullRequest(Text(item, "title"), Text(item, "url"), Text(item, "state"), string.IsNullOrEmpty(merge) ? null : merge,
                    head.Length == 0 ? null : head, mergedAt, fork, Text(item, "mergeable") is { Length: > 0 } mergeable ? mergeable : null,
                    Text(item, "headRefOid") is { Length: > 0 } sha ? sha : null, Checks(item),
                    item.TryGetProperty("autoMergeRequest", out var amr) && amr.ValueKind == JsonValueKind.Object));
            }

            return new TaskPullRequestListing(list, null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return TaskPullRequestListing.Failed($"gh pr list gave an unreadable answer ({ex.Message.Trim()})");
        }
    }

    /// <summary>The log of the failed steps of the workflow run a check belongs to (<c>gh run view --log-failed</c>), cut to its tail.</summary>
    public async Task<string?> FailureLogAsync(TaskPullRequestCheck check, CancellationToken ct)
    {
        var match = check.Url is null ? null : System.Text.RegularExpressions.Regex.Match(check.Url, @"/actions/runs/(\d+)");
        if (match is not { Success: true })
        {
            return null;
        }

        try
        {
            var result = await _run(["run", "view", match.Groups[1].Value, "--log-failed"], ct).ConfigureAwait(false);
            return result.Succeeded && result.StandardOutput.Length > 0
                ? (result.StandardOutput.Length > 200_000 ? result.StandardOutput[^200_000..] : result.StandardOutput)
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static List<TaskPullRequestCheck> Checks(JsonElement item)
    {
        var list = new List<TaskPullRequestCheck>();
        if (!item.TryGetProperty("statusCheckRollup", out var rollup) || rollup.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var check in rollup.EnumerateArray())
        {
            // A check run has name and conclusion; a status context has context and state.
            var name = Text(check, "name") is { Length: > 0 } n ? n : Text(check, "context");
            var conclusion = Text(check, "conclusion") is { Length: > 0 } c ? c : Text(check, "state");
            var url = Text(check, "detailsUrl") is { Length: > 0 } d ? d : Text(check, "targetUrl");
            list.Add(new TaskPullRequestCheck(name, conclusion.ToUpperInvariant(), url.Length == 0 ? null : url));
        }

        return list;
    }

    /// <summary>The source for a repository whose <paramref name="remote"/> points at GitHub, or null (no GitHub remote: the check stays on git).</summary>
    public static async Task<ITaskPullRequestSource?> ForRepositoryAsync(string repositoryFolder, string remote, CancellationToken ct,
        Func<IReadOnlyList<string>, CancellationToken, Task<ProcessResult>>? run = null)
    {
        var url = await GitClient.RunAsync(repositoryFolder, ["remote", "get-url", remote], ct).ConfigureAwait(false);
        return url.Succeeded && url.StandardOutput.Contains("github.com", StringComparison.OrdinalIgnoreCase)
            ? new GhTaskPullRequests(repositoryFolder, run)
            : null;
    }

    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
}
