using System.Globalization;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Intake;

namespace Autopilot.Core.PullRequests;

/// <summary>Where a comment was written on the pull request.</summary>
public enum PrFeedbackCommentKind { Inline, Review, Conversation }

/// <summary>One comment under a pull request. The text is untrusted. <see cref="Id"/> is unique within the pull request and kind.</summary>
public sealed record PrFeedbackComment(string Id, PrFeedbackCommentKind Kind, string Author, string Text, string? Path);

/// <summary>One check of a pull request. <see cref="RunId"/> is the workflow run behind it, when GitHub names one.</summary>
public sealed record PrFeedbackCheck(string Name, string Workflow, bool Failed, long? RunId);

public sealed record PrFeedbackSnapshot(
    bool Open,
    string HeadCommit,
    IReadOnlyList<PrFeedbackComment> Comments,
    IReadOnlyList<PrFeedbackCheck> Checks);

/// <summary>
/// What the pull request feedback needs from GitHub (ADR 0200). It reads, and it replies in a thread. It has no operation to merge,
/// approve, mark ready, resolve a conversation or change a branch protection: the service cannot do what the interface does not
/// offer, and a test pins the method list.
/// </summary>
public interface IPrFeedbackGateway
{
    Task<PrFeedbackSnapshot> ReadAsync(string repository, int number, CancellationToken ct);

    /// <summary>The log of the failed steps of one workflow run (<c>gh run view --log-failed</c>). Untrusted text.</summary>
    Task<string> FailedLogAsync(string repository, long runId, CancellationToken ct);

    /// <summary>Replies under <paramref name="comment"/>: in its thread for an inline comment, as a new comment otherwise.</summary>
    Task ReplyAsync(string repository, int number, PrFeedbackComment comment, string body, CancellationToken ct);
}

/// <summary>Reads and replies with the <c>gh</c> CLI the person is signed in with, arguments passed as a list through the process runner. No token is read or stored.</summary>
public sealed class GhCliPrFeedbackGateway(string? ghPath = null, TimeSpan? timeout = null, GhProcessRun? run = null) : IPrFeedbackGateway
{
    public async Task<PrFeedbackSnapshot> ReadAsync(string repository, int number, CancellationToken ct)
    {
        Guard(repository, number);
        var n = number.ToString(CultureInfo.InvariantCulture);
        var view = await RunAsync(["pr", "view", n, "--repo", repository, "--json", "state,headRefOid,comments,reviews,statusCheckRollup"], "read the pull request", ct).ConfigureAwait(false);
        var inline = await RunAsync(["api", $"repos/{repository}/pulls/{n}/comments", "--paginate", "--slurp"], "read the review comments", ct).ConfigureAwait(false);
        return Parse(view, inline);
    }

    public async Task<string> FailedLogAsync(string repository, long runId, CancellationToken ct)
    {
        Guard(repository, 1);
        if (runId <= 0)
        {
            throw new GitHubWriteException("not a run id");
        }

        return await RunAsync(["run", "view", runId.ToString(CultureInfo.InvariantCulture), "--repo", repository, "--log-failed"], "read the failed log", ct).ConfigureAwait(false);
    }

    public async Task ReplyAsync(string repository, int number, PrFeedbackComment comment, string body, CancellationToken ct)
    {
        Guard(repository, number);
        var n = number.ToString(CultureInfo.InvariantCulture);
        if (comment.Kind == PrFeedbackCommentKind.Inline && long.TryParse(comment.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
        {
            await RunAsync(["api", "--method", "POST", $"repos/{repository}/pulls/{n}/comments/{id.ToString(CultureInfo.InvariantCulture)}/replies", "-f", $"body={body}"], "reply in the thread", ct).ConfigureAwait(false);
            return;
        }

        await RunAsync(["pr", "comment", n, "--repo", repository, "--body", body], "reply on the pull request", ct).ConfigureAwait(false);
    }

    public static PrFeedbackSnapshot Parse(string viewJson, string inlineJson)
    {
        using var view = JsonDocument.Parse(viewJson);
        var root = view.RootElement;
        var open = Str(root, "state").Equals("OPEN", StringComparison.OrdinalIgnoreCase);
        var comments = new List<PrFeedbackComment>();

        if (Items(root, "comments") is { } conversation)
        {
            comments.AddRange(conversation.Select(c => new PrFeedbackComment(Str(c, "id"), PrFeedbackCommentKind.Conversation, Login(c, "author"), Str(c, "body"), null)));
        }

        if (Items(root, "reviews") is { } reviews)
        {
            comments.AddRange(reviews.Where(r => Str(r, "body").Length > 0).Select(r => new PrFeedbackComment(Str(r, "id"), PrFeedbackCommentKind.Review, Login(r, "author"), Str(r, "body"), null)));
        }

        if (!string.IsNullOrWhiteSpace(inlineJson))
        {
            using var inline = JsonDocument.Parse(inlineJson);
            var pages = inline.RootElement.ValueKind == JsonValueKind.Array ? inline.RootElement.EnumerateArray().ToList() : [];
            foreach (var c in pages.SelectMany(page => page.ValueKind == JsonValueKind.Array ? page.EnumerateArray().ToList() : [page]))
            {
                var id = c.TryGetProperty("id", out var raw) && raw.ValueKind == JsonValueKind.Number ? raw.GetInt64().ToString(CultureInfo.InvariantCulture) : string.Empty;
                comments.Add(new PrFeedbackComment(id, PrFeedbackCommentKind.Inline, Login(c, "user"), Str(c, "body"), Str(c, "path")));
            }
        }

        var checks = new List<PrFeedbackCheck>();
        foreach (var c in Items(root, "statusCheckRollup") ?? [])
        {
            var run = Str(c, "__typename");
            if (run.Equals("StatusContext", StringComparison.OrdinalIgnoreCase))
            {
                var state = Str(c, "state");
                checks.Add(new PrFeedbackCheck(Str(c, "context"), string.Empty, state is "FAILURE" or "ERROR", RunIdOf(Str(c, "targetUrl"))));
                continue;
            }

            var conclusion = Str(c, "conclusion");
            checks.Add(new PrFeedbackCheck(Str(c, "name"), Str(c, "workflowName"), conclusion is "FAILURE" or "TIMED_OUT" or "STARTUP_FAILURE", RunIdOf(Str(c, "detailsUrl"))));
        }

        return new PrFeedbackSnapshot(open, Str(root, "headRefOid"), comments, checks);
    }

    /// <summary>The workflow run id in a link such as <c>https://github.com/o/r/actions/runs/123/job/456</c>, or null.</summary>
    public static long? RunIdOf(string url)
    {
        var marker = "/actions/runs/";
        var at = url.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }

        var digits = new string(url[(at + marker.Length)..].TakeWhile(char.IsAsciiDigit).ToArray());
        return long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;
    }

    private static IEnumerable<JsonElement>? Items(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : null;

    private static string Str(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static string Login(JsonElement item, string name) =>
        item.TryGetProperty(name, out var user) && user.ValueKind == JsonValueKind.Object ? Str(user, "login") : string.Empty;

    private static void Guard(string repository, int number)
    {
        if (!GithubIntakeConfig.IsRepository(repository) || number <= 0)
        {
            throw new GitHubWriteException("not a repository and pull request number");
        }
    }

    private async Task<string> RunAsync(string[] arguments, string what, CancellationToken ct)
    {
        var result = await (run ?? Autopilot.Core.Process.ProcessRunner.RunAsync)(ghPath ?? "gh", arguments, Path.GetTempPath(), timeout ?? TimeSpan.FromSeconds(60),
            new Dictionary<string, string?> { ["GH_PROMPT_DISABLED"] = "1", ["NO_COLOR"] = "1" }, ct).ConfigureAwait(false);
        if (result.Succeeded)
        {
            return result.StandardOutput;
        }

        // The message is ours: it never carries output of gh.
        throw new GitHubWriteException(result.TimedOut
            ? $"gh did not answer in time ({what})"
            : result.ExitCode == -1 && result.StandardError.StartsWith("Could not start", StringComparison.Ordinal)
                ? "the gh CLI could not be started"
                : $"gh could not {what} (exit {result.ExitCode.ToString(CultureInfo.InvariantCulture)})");
    }
}
