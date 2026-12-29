using System.ComponentModel;
using System.Net.Http.Headers;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Process;

namespace Autopilot.Core.Intake;

/// <summary>An open issue as GitHub reports it. Everything in it is untrusted text, except the number.</summary>
public sealed record GitHubIssue(int Number, string Title, string Body, IReadOnlyList<string> Labels, string Url, string? Author, bool AuthorIsBot = false)
{
    /// <summary>
    /// True only when the issue was opened by the GitHub Actions bot account: the author's login is that account's and its
    /// type is a bot. A name in the title or the text does not count (ADR 0270).
    /// </summary>
    public bool FromActionsBot => AuthorIsBot && Author is "github-actions[bot]" or "app/github-actions" or "github-actions";
}

/// <summary>Reads the open issues of a repository. Read only; the one write is <see cref="IGitHubIssueCloser"/>.</summary>
public interface IGitHubIssueReader
{
    /// <summary>The open issues (never pull requests) that carry at least one of <paramref name="labels"/>.</summary>
    Task<IReadOnlyList<GitHubIssue>> ListOpenAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct);

    /// <summary>
    /// The numbers of the open issues (never pull requests) that carry none of <paramref name="labels"/>, so the intake
    /// never imports them. A reader that cannot tell returns none.
    /// </summary>
    Task<IReadOnlyList<int>> ListUnlabelledAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<int>>([]);

    /// <summary>
    /// The same open issues with their text, for the Inbox card (ADR 0279). A reader that only knows the numbers gives a bare issue
    /// for each; the card then offers the same Import with only a title.
    /// </summary>
    async Task<IReadOnlyList<GitHubIssue>> ListUnlabelledIssuesAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct) =>
        [.. (await ListUnlabelledAsync(repository, labels, ct).ConfigureAwait(false))
            .Select(n => new GitHubIssue(n, $"Issue #{n}", string.Empty, [], string.Empty, null))];

    /// <summary>
    /// <see cref="ListUnlabelledIssuesAsync"/> and whether the list is whole. A reader that stopped at its limit says so, and the
    /// intake then removes no card for being absent from it (ADR 0297).
    /// </summary>
    async Task<UnlabelledRead> ReadUnlabelledAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct) =>
        new(await ListUnlabelledIssuesAsync(repository, labels, ct).ConfigureAwait(false), true);

    /// <summary>One issue as it is on GitHub now (Import, ADR 0297). A reader that cannot read one issue throws <see cref="IntakeReadException"/>.</summary>
    Task<GitHubIssue> GetIssueAsync(string repository, int number, CancellationToken ct) =>
        throw new IntakeReadException("This reader cannot read a single issue.");
}

/// <summary>The open issues without a configured label; <see cref="Complete"/> is false when the reader's limit was reached.</summary>
public sealed record UnlabelledRead(IReadOnlyList<GitHubIssue> Issues, bool Complete);

/// <summary>The reading failed for a reason a person can act on (gh missing or not signed in, the repository is private or gone).</summary>
public class IntakeReadException(string message) : Exception(message);

/// <summary>Reads with the <c>gh</c> CLI the person is already signed in with, arguments passed as a list through the process runner.</summary>
public sealed class GhCliIssueReader(string? ghPath = null, TimeSpan? timeout = null) : IGitHubIssueReader
{
    private const int Limit = 100;

    public async Task<IReadOnlyList<GitHubIssue>> ListOpenAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct)
    {
        Guard(repository, labels);
        var found = new SortedDictionary<int, GitHubIssue>();
        foreach (var label in labels)
        {
            var args = new[] { "issue", "list", "--repo", repository, "--state", "open", "--label", label, "--limit", Limit.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json", "number,title,body,labels,url,author" };
            ProcessResult result;
            try
            {
                result = await ProcessRunner.RunAsync(ghPath ?? "gh", args, Path.GetTempPath(), timeout ?? TimeSpan.FromSeconds(60),
                    new Dictionary<string, string?> { ["GH_PROMPT_DISABLED"] = "1", ["NO_COLOR"] = "1" }, ct).ConfigureAwait(false);
            }
            catch (Win32Exception ex)
            {
                throw new GhUnavailableException($"The gh CLI could not be started ({ex.Message}).");
            }

            if (result is { ExitCode: -1, TimedOut: false } && result.StandardError.StartsWith("Could not start", StringComparison.Ordinal))
            {
                throw new GhUnavailableException("The gh CLI could not be started.");
            }

            if (!result.Succeeded)
            {
                throw new IntakeReadException(result.TimedOut
                    ? "gh did not answer in time."
                    : $"gh could not read the issues of {repository}: {FirstLine(result.StandardError, result.StandardOutput)}");
            }

            foreach (var issue in Parse(result.StandardOutput))
            {
                found[issue.Number] = issue;
            }
        }

        return [.. found.Values];
    }

    public async Task<IReadOnlyList<int>> ListUnlabelledAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct) =>
        [.. (await ListUnlabelledIssuesAsync(repository, labels, ct).ConfigureAwait(false)).Select(i => i.Number)];

    public async Task<IReadOnlyList<GitHubIssue>> ListUnlabelledIssuesAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct) =>
        (await ReadUnlabelledAsync(repository, labels, ct).ConfigureAwait(false)).Issues;

    public async Task<UnlabelledRead> ReadUnlabelledAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct)
    {
        Guard(repository, labels);
        var args = new[] { "issue", "list", "--repo", repository, "--state", "open", "--limit", Limit.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json", "number,title,body,labels,url,author" };
        var all = Parse(await RunAsync(repository, args, ct).ConfigureAwait(false));
        return new UnlabelledRead(Unlabelled(all, labels), all.Count < Limit);
    }

    public async Task<GitHubIssue> GetIssueAsync(string repository, int number, CancellationToken ct)
    {
        Guard(repository, []);
        var args = new[] { "issue", "view", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--repo", repository, "--json", "number,title,body,labels,url,author" };
        var json = await RunAsync(repository, args, ct).ConfigureAwait(false);
        return Parse("[" + json + "]").FirstOrDefault(i => i.Number == number)
            ?? throw new IntakeReadException($"gh gave no issue #{number} of {repository}.");
    }

    private async Task<string> RunAsync(string repository, string[] args, CancellationToken ct)
    {
        ProcessResult result;
        try
        {
            result = await ProcessRunner.RunAsync(ghPath ?? "gh", args, Path.GetTempPath(), timeout ?? TimeSpan.FromSeconds(60),
                new Dictionary<string, string?> { ["GH_PROMPT_DISABLED"] = "1", ["NO_COLOR"] = "1" }, ct).ConfigureAwait(false);
        }
        catch (Win32Exception ex)
        {
            throw new GhUnavailableException($"The gh CLI could not be started ({ex.Message}).");
        }

        if (result is { ExitCode: -1, TimedOut: false } && result.StandardError.StartsWith("Could not start", StringComparison.Ordinal))
        {
            throw new GhUnavailableException("The gh CLI could not be started.");
        }

        if (!result.Succeeded)
        {
            throw new IntakeReadException(result.TimedOut
                ? "gh did not answer in time."
                : $"gh could not read the issues of {repository}: {FirstLine(result.StandardError, result.StandardOutput)}");
        }

        return result.StandardOutput;
    }

    internal static IReadOnlyList<GitHubIssue> Unlabelled(IEnumerable<GitHubIssue> issues, IReadOnlyList<string> labels) =>
        [.. issues.Where(i => !labels.Any(l => i.Labels.Contains(l, StringComparer.OrdinalIgnoreCase))).OrderBy(i => i.Number)];

    internal static void Guard(string repository, IReadOnlyList<string> labels)
    {
        if (!GithubIntakeConfig.IsRepository(repository))
        {
            throw new IntakeReadException($"\"{repository}\" is not a repository name (owner/name).");
        }

        foreach (var label in labels)
        {
            if (!GithubIntakeConfig.IsLabel(label))
            {
                throw new IntakeReadException($"\"{label}\" is not a plain label name.");
            }
        }
    }

    public static IReadOnlyList<GitHubIssue> Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        using var document = JsonDocument.Parse(json);
        var issues = new List<GitHubIssue>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("number", out var number) || !number.TryGetInt32(out var n) || n <= 0)
            {
                continue;
            }

            var labels = item.TryGetProperty("labels", out var l) && l.ValueKind == JsonValueKind.Array
                ? l.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() : x.TryGetProperty("name", out var name) ? name.GetString() : null).OfType<string>().ToList()
                : [];
            var author = item.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("login", out var login) ? login.GetString() : null;
            // gh says is_bot, the REST API says type "Bot"; both come from GitHub's own account record, not from the text.
            var isBot = a.ValueKind == JsonValueKind.Object
                && ((a.TryGetProperty("is_bot", out var bot) && bot.ValueKind == JsonValueKind.True)
                    || (a.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "Bot"));
            issues.Add(new GitHubIssue(n, Str(item, "title"), Str(item, "body"), labels, Str(item, "url"), author, isBot));
        }

        return issues;
    }

    internal static string Str(JsonElement item, string name) => item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static string FirstLine(string error, string output)
    {
        var text = (string.IsNullOrWhiteSpace(error) ? output : error).Trim();
        var line = text.Split('\n', 2)[0].Trim();
        return line.Length == 0 ? "no message" : line.Length > 200 ? line[..200] : line;
    }
}

/// <summary>gh is not installed; the public REST API may still do for a public repository.</summary>
public sealed class GhUnavailableException(string message) : IntakeReadException(message);

/// <summary>
/// Reads a public repository through the public REST API, without a token. Used only when gh cannot be started.
/// </summary>
public sealed class PublicRestIssueReader(HttpMessageHandler? handler = null) : IGitHubIssueReader
{
    public async Task<IReadOnlyList<GitHubIssue>> ListOpenAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct)
    {
        GhCliIssueReader.Guard(repository, labels);
        using var client = NewClient();
        var found = new SortedDictionary<int, GitHubIssue>();
        foreach (var label in labels)
        {
            foreach (var issue in await ReadAsync(client, repository, $"&labels={Uri.EscapeDataString(label)}", ct).ConfigureAwait(false))
            {
                found[issue.Number] = issue;
            }
        }

        return [.. found.Values];
    }

    public async Task<IReadOnlyList<int>> ListUnlabelledAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct) =>
        [.. (await ListUnlabelledIssuesAsync(repository, labels, ct).ConfigureAwait(false)).Select(i => i.Number)];

    public async Task<IReadOnlyList<GitHubIssue>> ListUnlabelledIssuesAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct) =>
        (await ReadUnlabelledAsync(repository, labels, ct).ConfigureAwait(false)).Issues;

    public async Task<UnlabelledRead> ReadUnlabelledAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct)
    {
        GhCliIssueReader.Guard(repository, labels);
        using var client = NewClient();
        var (issues, rawCount) = await ReadPageAsync(client, $"https://api.github.com/repos/{repository}/issues?state=open&per_page={PageSize}", repository, ct).ConfigureAwait(false);
        return new UnlabelledRead(GhCliIssueReader.Unlabelled(issues, labels), rawCount < PageSize);
    }

    public async Task<GitHubIssue> GetIssueAsync(string repository, int number, CancellationToken ct)
    {
        GhCliIssueReader.Guard(repository, []);
        using var client = NewClient();
        var (issues, _) = await ReadPageAsync(client, $"https://api.github.com/repos/{repository}/issues/{number}", repository, ct).ConfigureAwait(false);
        return issues.FirstOrDefault(i => i.Number == number)
            ?? throw new IntakeReadException($"GitHub gave no issue #{number} of {repository} (a pull request is not an issue).");
    }

    private const int PageSize = 100;

    private HttpClient NewClient()
    {
        var client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(60);
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("autopilot-intake", "1"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private static async Task<List<GitHubIssue>> ReadAsync(HttpClient client, string repository, string query, CancellationToken ct) =>
        (await ReadPageAsync(client, $"https://api.github.com/repos/{repository}/issues?state=open&per_page={PageSize}{query}", repository, ct).ConfigureAwait(false)).Issues;

    /// <summary>One answer: the issues in it (pull requests left out) and how many items it held. An object answer is one issue.</summary>
    private static async Task<(List<GitHubIssue> Issues, int RawCount)> ReadPageAsync(HttpClient client, string url, string repository, CancellationToken ct)
    {
        using var response = await client.GetAsync(url, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new IntakeReadException($"GitHub answered {(int)response.StatusCode} for {repository}. The repository must be public to be read without gh.");
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var items = document.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement.EnumerateArray().ToList() : [document.RootElement];
        var issues = new List<GitHubIssue>();
        foreach (var item in items)
        {
            if (item.TryGetProperty("pull_request", out _))
            {
                continue;
            }

            issues.AddRange(GhCliIssueReader.Parse("[" + item.GetRawText().Replace("\"html_url\"", "\"url\"").Replace("\"user\"", "\"author\"") + "]"));
        }

        return (issues, items.Count);
    }
}

/// <summary>gh first; when it cannot be started, the public REST API.</summary>
public sealed class DefaultIssueReader(IGitHubIssueReader? primary = null, IGitHubIssueReader? fallback = null) : IGitHubIssueReader
{
    public async Task<IReadOnlyList<GitHubIssue>> ListOpenAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct)
    {
        try
        {
            return await (primary ?? new GhCliIssueReader()).ListOpenAsync(repository, labels, ct).ConfigureAwait(false);
        }
        catch (GhUnavailableException)
        {
            return await (fallback ?? new PublicRestIssueReader()).ListOpenAsync(repository, labels, ct).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<int>> ListUnlabelledAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct)
    {
        try
        {
            return await (primary ?? new GhCliIssueReader()).ListUnlabelledAsync(repository, labels, ct).ConfigureAwait(false);
        }
        catch (GhUnavailableException)
        {
            return await (fallback ?? new PublicRestIssueReader()).ListUnlabelledAsync(repository, labels, ct).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<GitHubIssue>> ListUnlabelledIssuesAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct) =>
        (await ReadUnlabelledAsync(repository, labels, ct).ConfigureAwait(false)).Issues;

    public async Task<UnlabelledRead> ReadUnlabelledAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct)
    {
        try
        {
            return await (primary ?? new GhCliIssueReader()).ReadUnlabelledAsync(repository, labels, ct).ConfigureAwait(false);
        }
        catch (GhUnavailableException)
        {
            return await (fallback ?? new PublicRestIssueReader()).ReadUnlabelledAsync(repository, labels, ct).ConfigureAwait(false);
        }
    }

    public async Task<GitHubIssue> GetIssueAsync(string repository, int number, CancellationToken ct)
    {
        try
        {
            return await (primary ?? new GhCliIssueReader()).GetIssueAsync(repository, number, ct).ConfigureAwait(false);
        }
        catch (GhUnavailableException)
        {
            return await (fallback ?? new PublicRestIssueReader()).GetIssueAsync(repository, number, ct).ConfigureAwait(false);
        }
    }
}
