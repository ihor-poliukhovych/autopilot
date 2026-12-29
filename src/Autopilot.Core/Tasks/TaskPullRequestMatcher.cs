using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Git;

namespace Autopilot.Core.Tasks;

/// <summary>The pull request that proves a task's merge, or why none counts: <paramref name="Ambiguity"/> is set when more than one could be it.</summary>
public sealed record TaskPullRequestMatch(TaskPullRequest? Merged, bool Open = false, string? Ambiguity = null);

/// <summary>
/// Finds a task's merged pull request among the listed ones (ADR 0121). A title that starts with <c>#&lt;number&gt; </c> wins.
/// Else the pull request is found by its head branch or by a title equal to the task's, and then only when exactly one fits.
/// </summary>
public sealed partial class TaskPullRequestMatcher(AutopilotConfig naming, IReadOnlyList<LocalTask> allTasks)
{
    /// <param name="runBranch">The branch of the task's last run, or empty.</param>
    /// <param name="anySegment">
    /// Also take a branch that has the task id as a whole path segment (<c>task/80-slug</c>). Only for a task a person closed
    /// or is closing: branches are often named after issue numbers, which must never close an open task by themselves.
    /// </param>
    public TaskPullRequestMatch For(LocalTask task, string runBranch, IReadOnlyList<TaskPullRequest> pullRequests, bool anySegment)
    {
        var numbered = pullRequests.Where(pr => pr.IsFor(task.Number)).ToList();
        if (numbered.Any(pr => pr.IsOpen))
        {
            return new TaskPullRequestMatch(null, Open: true);
        }

        if (numbered.FirstOrDefault(pr => pr.IsMerged) is { } first)
        {
            return new TaskPullRequestMatch(first);
        }

        var branches = NamingTemplates.TaskBranchNames(naming, task.Id).Append(runBranch).ToHashSet(StringComparer.Ordinal);
        var titles = TitlesOf(task);
        bool ByBranch(TaskPullRequest pr) => !pr.FromFork && pr.Head is { Length: > 0 } head
            && (branches.Contains(head) || (anySegment && HasSegment(head, task.Id)));

        // A title that starts with another task's number belongs to that task.
        var others = pullRequests.Where(pr => !NumberedTitle().IsMatch(pr.Title) && (ByBranch(pr) || titles.Contains(pr.Title.Trim()))).ToList();
        if (others.Any(pr => pr.IsOpen))
        {
            return new TaskPullRequestMatch(null, Open: true);
        }

        // Merged before the task existed, it is older work with the same branch or title (a repeating task, an issue number).
        var merged = others.Where(pr => pr.IsMerged && !MergedBefore(pr, task)).ToList();
        if (merged.Count > 1)
        {
            return new TaskPullRequestMatch(null, Ambiguity:
                $"{merged.Count} merged pull requests match task {task.Number} ({string.Join(", ", merged.Select(pr => pr.Url))}), so none is recorded");
        }

        if (merged.Count == 1 && !ByBranch(merged[0]))
        {
            var title = merged[0].Title.Trim();
            var same = allTasks.Where(t => !MergedBefore(merged[0], t) && TitlesOf(t).Contains(title)).Select(t => t.Number).ToList();
            if (same.Count > 1)
            {
                return new TaskPullRequestMatch(null, Ambiguity:
                    $"{merged[0].Url} has the title of tasks {string.Join(", ", same)}, so it is recorded for none");
            }
        }

        return new TaskPullRequestMatch(merged.FirstOrDefault());
    }

    private static bool MergedBefore(TaskPullRequest pr, LocalTask task) => pr.MergedAt is { } at && at < task.CreatedAt;

    /// <summary>The titles a pull request of this task can have: the task title, plain or in the project's title template.</summary>
    private HashSet<string> TitlesOf(LocalTask task)
    {
        var item = new WorkItem(task.Id, task.Title, task.Body, task.Labels);
        return new[] { NamingTemplates.OneLine(task.Title), NamingTemplates.PullRequestTitle(naming, item), NamingTemplates.PullRequestTitleOverride(naming, item) }
            .Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!.Trim()).ToHashSet(StringComparer.Ordinal);
    }

    private static bool HasSegment(string branch, string id) => branch.Split('/').Any(part =>
        part == id
        // "80-slug" names the number 80; "8-1-0" is a version, not the number 8.
        || (part.Length > id.Length + 1 && part.StartsWith(id, StringComparison.Ordinal) && part[id.Length] is '-' or '_' && char.IsLetter(part[id.Length + 1])));

    [GeneratedRegex("^#[0-9]+ ")]
    private static partial Regex NumberedTitle();
}
