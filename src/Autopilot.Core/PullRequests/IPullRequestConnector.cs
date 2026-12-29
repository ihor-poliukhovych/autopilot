using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Autopilot.Core.Process;

namespace Autopilot.Core.PullRequests;

/// <summary>A draft pull request to open. <see cref="ExternalId"/> is the tracker item to link, when the tracker can link one.</summary>
public sealed record PullRequestDraft(string SourceBranch, string TargetBranch, string Title, string Description, string? ExternalId = null);

/// <summary><see cref="Created"/> false means a pull request for the branch was already open and was reused.</summary>
public sealed record OpenedPullRequest(int Number, string Url, bool Created);

/// <summary>One finding of a review, tied to a line of the new side of a file.</summary>
public sealed record ReviewLine(string File, int Line, string Text);

/// <summary>
/// A review to post under a pull request: a summary and the findings. <see cref="Key"/> is the idempotency key; a review
/// that was posted under the same key is not posted again.
/// </summary>
public sealed record PullRequestReview(int Number, string Key, string Summary, IReadOnlyList<ReviewLine> Lines)
{
    private static readonly JsonSerializerOptions Options = SharedFormats.WebJson;

    private sealed record FileShape(string? Summary, IReadOnlyList<ReviewLine>? Comments);

    /// <summary>
    /// Reads <c>{"summary": "...", "comments": [{"file": "src/A.cs", "line": 12, "text": "..."}]}</c>. The key is the hash of
    /// the pull request number and the content, so the same review is one review. Throws <see cref="FormatException"/>
    /// with the reason when the text is not a review.
    /// </summary>
    public static PullRequestReview Parse(int number, string json)
    {
        FileShape? shape;
        try
        {
            shape = JsonSerializer.Deserialize<FileShape>(json, Options);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"The review is not valid JSON: {ex.Message}");
        }

        var summary = shape?.Summary?.Trim() ?? string.Empty;
        var lines = shape?.Comments ?? [];
        if (summary.Length == 0)
        {
            throw new FormatException("The review needs a \"summary\".");
        }

        foreach (var line in lines)
        {
            if (line is null || string.IsNullOrWhiteSpace(line.File) || line.Line <= 0 || string.IsNullOrWhiteSpace(line.Text))
            {
                throw new FormatException("Every entry of \"comments\" needs a \"file\", a \"line\" above 0 and a \"text\".");
            }
        }

        var content = new StringBuilder().Append(number.ToString(CultureInfo.InvariantCulture)).Append('\n').Append(summary);
        foreach (var line in lines)
        {
            content.Append('\n').Append(line.File).Append(':').Append(line.Line.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(line.Text);
        }

        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content.ToString())))[..16];
        return new PullRequestReview(number, key, summary, lines);
    }
}

/// <summary>
/// The write tier of a tracker for pull requests (ADR 0206): open a draft and post a review as comments. It has no call
/// that marks a pull request ready, votes, sets auto-complete, merges or closes: a person does that. Both calls are
/// safe to repeat.
/// </summary>
public interface IPullRequestConnector
{
    /// <summary>A short name for messages and history, such as "azure-devops" or "github".</summary>
    string Name { get; }

    /// <summary>Opens a draft pull request, or returns the open one from the same branch.</summary>
    Task<OpenedPullRequest> OpenDraftAsync(PullRequestDraft draft, CancellationToken ct);

    /// <summary>Posts the review and says in words what was written and what was already there. Throws when the tracker refused.</summary>
    Task<IReadOnlyList<string>> PostReviewAsync(PullRequestReview review, CancellationToken ct);
}

/// <summary>
/// Pull requests on GitHub through the <c>gh</c> command line the person is signed in with, run in the repository folder
/// with the arguments passed as a list. A review is one comment: the summary, then one line per finding with its file
/// and line. The comment ends with <c>ref:review:&lt;key&gt;</c>; when that line is already there nothing is posted.
/// </summary>
public sealed class GitHubPullRequestConnector(string repositoryFolder, Func<IReadOnlyList<string>, CancellationToken, Task<ProcessResult>>? run = null) : IPullRequestConnector
{
    public const string TypeName = "github";
    public const string CommentMarker = "Written by Autopilot";

    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<ProcessResult>> _run = run
        ?? ((args, ct) => ProcessRunner.RunAsync("gh", args, repositoryFolder, TimeSpan.FromMinutes(2),
            new Dictionary<string, string?> { ["GH_PROMPT_DISABLED"] = "1", ["NO_COLOR"] = "1" }, ct));

    public string Name => TypeName;

    public async Task<OpenedPullRequest> OpenDraftAsync(PullRequestDraft draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (PullRequestTextGuard.Refusal(("title", draft.Title), ("description", draft.Description)) is { } refusal)
        {
            throw new InvalidOperationException(refusal);
        }

        var list = await GhAsync(["pr", "list", "--head", draft.SourceBranch, "--base", draft.TargetBranch, "--state", "open", "--json", "number,url"], "list the pull requests", ct).ConfigureAwait(false);
        using (var doc = Json(list, "[]"))
        {
            var open = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().FirstOrDefault() : default;
            if (open.ValueKind == JsonValueKind.Object && open.TryGetProperty("number", out var n) && n.TryGetInt32(out var existing))
            {
                return new OpenedPullRequest(existing, open.TryGetProperty("url", out var u) ? u.GetString() ?? string.Empty : string.Empty, false);
            }
        }

        var created = await GhAsync(["pr", "create", "--draft", "--base", draft.TargetBranch, "--head", draft.SourceBranch, "--title", draft.Title, "--body", draft.Description], "open the pull request", ct).ConfigureAwait(false);
        var url = created.Trim().Split('\n').LastOrDefault(l => l.StartsWith("http", StringComparison.OrdinalIgnoreCase))?.Trim() ?? created.Trim();
        return int.TryParse(url.TrimEnd('/').Split('/').Last(), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? new OpenedPullRequest(number, url, true)
            : throw new InvalidOperationException($"gh opened the pull request but gave no address: {url}");
    }

    public async Task<IReadOnlyList<string>> PostReviewAsync(PullRequestReview review, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (PullRequestTextGuard.RefusalOfReview(review) is { } refusal)
        {
            throw new InvalidOperationException(refusal);
        }

        var number =review.Number.ToString(CultureInfo.InvariantCulture);
        var reference = "ref:review:" + review.Key;
        var view = await GhAsync(["pr", "view", number, "--json", "comments"], "read the pull request", ct).ConfigureAwait(false);
        using (var doc = Json(view, "{}"))
        {
            if (doc.RootElement.TryGetProperty("comments", out var comments) && comments.ValueKind == JsonValueKind.Array
                && comments.EnumerateArray().Any(c => c.TryGetProperty("body", out var b) && (b.GetString() ?? string.Empty).Contains(reference, StringComparison.Ordinal)))
            {
                return ["review already posted"];
            }
        }

        await GhAsync(["pr", "comment", number, "--body", Body(review, reference)], "post the review", ct).ConfigureAwait(false);
        return [review.Lines.Count == 0 ? "review comment added" : $"review comment added with {review.Lines.Count} finding(s)"];
    }

    /// <summary>The comment text: the marker, the summary, the findings as a list, the reference line.</summary>
    public static string Body(PullRequestReview review, string reference)
    {
        var text = new StringBuilder().Append("**").Append(CommentMarker).Append("**\n\n").Append(review.Summary);
        if (review.Lines.Count > 0)
        {
            text.Append('\n');
            foreach (var line in review.Lines)
            {
                text.Append("\n- `").Append(line.File).Append(':').Append(line.Line.ToString(CultureInfo.InvariantCulture)).Append("` ")
                    .Append(line.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\n  ", StringComparison.Ordinal));
            }
        }

        return text.Append("\n\n").Append(reference).ToString();
    }

    private static JsonDocument Json(string text, string empty)
    {
        try
        {
            return JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? empty : text);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("gh gave an answer that is not JSON.");
        }
    }

    private async Task<string> GhAsync(IReadOnlyList<string> args, string what, CancellationToken ct)
    {
        ProcessResult result;
        try
        {
            result = await _run(args, ct).ConfigureAwait(false);
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException($"The gh CLI could not be started ({ex.Message}).");
        }

        if (!result.Succeeded)
        {
            var reason = result.TimedOut
                ? "gh did not answer in time"
                : new[] { result.StandardError, result.StandardOutput }.SelectMany(t => (t ?? string.Empty).Split('\n')).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "no message";
            throw new InvalidOperationException($"gh could not {what}: {reason}");
        }

        return result.StandardOutput;
    }
}
