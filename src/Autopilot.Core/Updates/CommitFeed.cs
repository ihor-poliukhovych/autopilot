using System.Text.Json;

namespace Autopilot.Core.Updates;

/// <summary>One commit of main: the short hash and the first line of its message.</summary>
public sealed record CommitLine(string Sha, string Subject);

/// <summary>What main has that the installed build does not: the head commit, how far behind, and what the commits say (newest first).</summary>
public sealed record UpdateInfo(string Head, int? Behind, IReadOnlyList<CommitLine> Commits, string CompareUrl)
{
    /// <summary>The installed commit this finding was compared with. It says nothing about any other build.</summary>
    public string? From { get; init; }

    /// <summary>True when this is a release on the package feed (<see cref="Head"/> is its version), not a commit of main.</summary>
    public bool IsRelease { get; init; }

    public string HeadShort => IsRelease || Head.Length <= 7 ? Head : Head[..7];
}

public enum UpdateOutcome
{
    /// <summary>The installed commit is the head of main (or contains it).</summary>
    UpToDate,

    /// <summary>Main has commits the installed build does not.</summary>
    Available,

    /// <summary>Offline, rate limited, no commit known for this build, or an answer that could not be used. Never shown as an error.</summary>
    Unknown,
}

public sealed record UpdateCheck(UpdateOutcome Outcome, UpdateInfo? Latest);

/// <summary>Where main is read from. The defaults are the public GitHub repository; tests point it at a fake feed.</summary>
public sealed record CommitFeedOptions
{
    public const string Repository = "ihor-poliukhovych/autopilot";

    /// <summary>The head commit of main.</summary>
    public string HeadUrl { get; init; } = $"https://api.github.com/repos/{Repository}/commits/main";

    /// <summary>The comparison of the installed commit with main; <c>{base}</c> and <c>{head}</c> are replaced.</summary>
    public string CompareUrl { get; init; } = $"https://api.github.com/repos/{Repository}/compare/{{base}}...{{head}}";

    /// <summary>The page a person can open to see the same comparison.</summary>
    public string CompareWebUrl { get; init; } = $"https://github.com/{Repository}/compare/{{base}}...{{head}}";

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>The most commits whose subjects are kept.</summary>
    public int MaxCommits { get; init; } = 30;
}

/// <summary>
/// Asks GitHub for the head commit of main and, when it differs from the installed commit, for the comparison. Each is one
/// GET with no body, no cookies and no sign-in; the only value in the address is a commit of the public repository. Any failure
/// is <see cref="UpdateOutcome.Unknown"/>, never an exception.
/// </summary>
public sealed class CommitFeed(HttpClient http, CommitFeedOptions? options = null)
{
    private readonly CommitFeedOptions _options = options ?? new CommitFeedOptions();

    public async Task<UpdateCheck> CheckAsync(AppVersion current, CancellationToken ct)
    {
        if (current.Commit is not { Length: >= 7 } installed)
        {
            return new UpdateCheck(UpdateOutcome.Unknown, null);
        }

        try
        {
            using var head = await GetAsync(_options.HeadUrl, ct).ConfigureAwait(false);
            if (head is null || !head.RootElement.TryGetProperty("sha", out var shaElement) || shaElement.GetString() is not { Length: >= 7 } sha || !sha.All(char.IsAsciiHexDigit))
            {
                return new UpdateCheck(UpdateOutcome.Unknown, null);
            }

            sha = sha.ToLowerInvariant();
            if (sha.StartsWith(installed, StringComparison.OrdinalIgnoreCase))
            {
                return new UpdateCheck(UpdateOutcome.UpToDate, null);
            }

            var web = _options.CompareWebUrl.Replace("{base}", installed, StringComparison.Ordinal).Replace("{head}", sha[..7], StringComparison.Ordinal);
            var subject = head.RootElement.TryGetProperty("commit", out var c) && c.TryGetProperty("message", out var m) ? FirstLine(m.GetString()) : string.Empty;
            var headOnly = new UpdateInfo(sha, null, [new CommitLine(sha[..7], subject)], web) { From = installed };
            using var compare = await GetAsync(_options.CompareUrl.Replace("{base}", installed, StringComparison.Ordinal).Replace("{head}", sha, StringComparison.Ordinal), ct).ConfigureAwait(false);
            if (compare is null)
            {
                // The installed commit is not on GitHub (a local commit): main still differs, but the count is unknown.
                return new UpdateCheck(UpdateOutcome.Available, headOnly);
            }

            var root = compare.RootElement;
            if (root.TryGetProperty("status", out var status) && status.GetString() == "behind")
            {
                // The installed build is ahead of main: nothing to install.
                return new UpdateCheck(UpdateOutcome.UpToDate, null);
            }

            var behind = root.TryGetProperty("ahead_by", out var ahead) && ahead.TryGetInt32(out var n) ? n : (int?)null;
            var lines = new List<CommitLine>();
            if (root.TryGetProperty("commits", out var commits) && commits.ValueKind == JsonValueKind.Array)
            {
                foreach (var commit in commits.EnumerateArray())
                {
                    var id = commit.TryGetProperty("sha", out var s) ? s.GetString() : null;
                    var text = commit.TryGetProperty("commit", out var cc) && cc.TryGetProperty("message", out var mm) ? FirstLine(mm.GetString()) : string.Empty;
                    if (id is { Length: >= 7 })
                    {
                        lines.Add(new CommitLine(id[..7], text));
                    }
                }
            }

            lines.Reverse();
            return new UpdateCheck(UpdateOutcome.Available, new UpdateInfo(sha, behind, lines.Count == 0 ? headOnly.Commits : [.. lines.Take(_options.MaxCommits)], web) { From = installed });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or InvalidOperationException or IOException)
        {
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            return new UpdateCheck(UpdateOutcome.Unknown, null);
        }
    }

    private static string FirstLine(string? message) => (message ?? string.Empty).ReplaceLineEndings("\n").Split('\n')[0].Trim();

    /// <summary>One plain GET. Null for any answer that is not a success.</summary>
    private async Task<JsonDocument?> GetAsync(string url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_options.Timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", "autopilot-update-check");
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            if ((int)response.StatusCode >= 500 || response.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests)
            {
                throw new HttpRequestException("The feed did not answer.");
            }

            return null;
        }

        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
    }
}
