using System.Text.RegularExpressions;

namespace Autopilot.Core.Intake;

/// <summary>
/// The first line a tracker importer writes into the body of a task to say where it came from. The importers build it here,
/// and triage removes it before it looks for the links of a task (ADR 0275), so that the line asks nobody to trust a site.
/// </summary>
public static partial class ImportSourceLine
{
    private const string GitHubIssuePrefix = "From GitHub issue ";
    private const string PullRequestPrefix = "From the integration pull request ";

    [GeneratedRegex(@"^[\w.-]+/[\w.-]+#\d+$")]
    private static partial Regex ItemName();

    /// <summary>The line of an imported GitHub issue; <paramref name="name"/> is <c>owner/repo#N</c>.</summary>
    public static string GitHubIssue(string name, string url) => $"{GitHubIssuePrefix}{name}: {url}";

    /// <summary>The line of a task made from the integration pull request; <paramref name="name"/> is <c>owner/repo#N</c>.</summary>
    public static string PullRequest(string name, string url) => $"{PullRequestPrefix}{name}: {url}";

    /// <summary>
    /// The body without the importer's line for the task's own link <paramref name="url"/>. A line that differs in any way,
    /// or that names another address, stays.
    /// </summary>
    public static string Remove(string body, string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return body;
        }

        return string.Join('\n', body.Split('\n').Where(line => !IsFor(line.TrimEnd('\r'), url)));
    }

    private static bool IsFor(string line, string url)
    {
        var prefix = line.StartsWith(GitHubIssuePrefix, StringComparison.Ordinal) ? GitHubIssuePrefix
            : line.StartsWith(PullRequestPrefix, StringComparison.Ordinal) ? PullRequestPrefix : null;
        var end = ": " + url;
        return prefix is not null && line.Length > prefix.Length + end.Length && line.EndsWith(end, StringComparison.Ordinal)
            && ItemName().IsMatch(line[prefix.Length..^end.Length]);
    }
}
