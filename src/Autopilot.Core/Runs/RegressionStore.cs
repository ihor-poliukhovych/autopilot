using System.Globalization;
using System.Text.RegularExpressions;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Runs;

/// <summary>The kinds of a regression link (task 681). The text is what the table stores.</summary>
public static class RegressionKinds
{
    /// <summary>The merge into the integration branch was undone.</summary>
    public const string MergeUndone = "merge-undone";

    /// <summary>The build or tests after the merge failed.</summary>
    public const string VerifyFailed = "verify-failed";

    /// <summary>A task merged in the last 14 days was reopened.</summary>
    public const string Reopened = "reopened";

    /// <summary>A bug task names a task merged in the last 14 days.</summary>
    public const string BugTask = "bug-task";
}

/// <summary>
/// Regression links: a record, per merged task, of a sign of trouble after its merge. It is a proxy for incidents and only
/// records and counts: trust levels, gate decisions and park or re-check behaviour never read it (task 681).
/// </summary>
public sealed partial class RegressionStore(Workspace.Workspace workspace, string projectKey)
{
    /// <summary>A reopened task or a bug task counts as a regression when the task was merged at most this many days before.</summary>
    public const int WindowDays = 14;

    /// <summary>
    /// Stores one link. The same task, kind and source is one link: false when it was already there.
    /// <paramref name="source"/> is what raised it, for a bug task its number; empty when nothing did.
    /// </summary>
    public bool Record(string workItemId, string kind, string source = "", DateTimeOffset? now = null)
    {
        using var connection = workspace.Open();
        return RecordIn(connection, workItemId, kind, source, now ?? TimeProvider.System.GetUtcNow());
    }

    /// <summary>A reopened task: one 'reopened' link when the task was merged within <see cref="WindowDays"/> days, none otherwise.</summary>
    public bool RecordReopened(string workItemId, DateTimeOffset? now = null)
    {
        using var connection = workspace.Open();
        return RecordReopenedIn(connection, workItemId, now ?? TimeProvider.System.GetUtcNow());
    }

    /// <summary>
    /// A new bug task: one 'bug-task' link, with the bug task's number as the source, for every <c>#id</c> in its title or
    /// body that names a task merged within <see cref="WindowDays"/> days. Returns how many links were stored.
    /// </summary>
    public int RecordBugTask(int bugNumber, string title, string? body, DateTimeOffset? now = null)
    {
        using var connection = workspace.Open();
        return RecordBugTaskIn(connection, bugNumber, title, body, now ?? TimeProvider.System.GetUtcNow());
    }

    /// <summary>The same as <see cref="RecordReopened"/>, on a connection (a transaction of the caller).</summary>
    public bool RecordReopenedIn(SqliteConnection connection, string workItemId, DateTimeOffset now) =>
        MergedWithinWindow(connection, workItemId, now) && RecordIn(connection, workItemId, RegressionKinds.Reopened, string.Empty, now);

    /// <summary>The same as <see cref="RecordBugTask"/>, on a connection (a transaction of the caller).</summary>
    public int RecordBugTaskIn(SqliteConnection connection, int bugNumber, string title, string? body, DateTimeOffset now)
    {
        var source = bugNumber.ToString(CultureInfo.InvariantCulture);
        var stored = 0;
        foreach (var id in NamedTasks(title, body))
        {
            if (MergedWithinWindow(connection, id, now) && RecordIn(connection, id, RegressionKinds.BugTask, source, now))
            {
                stored++;
            }
        }

        return stored;
    }

    private bool RecordIn(SqliteConnection connection, string workItemId, string kind, string source, DateTimeOffset now) =>
        Db.Execute(connection,
            "INSERT OR IGNORE INTO regression_links (project_key, work_item_id, kind, source, recorded_at) VALUES ($k, $i, $kind, $s, $at)",
            ("$k", projectKey), ("$i", workItemId), ("$kind", kind), ("$s", source), ("$at", Db.Stamp(now))) > 0;

    /// <summary>Whether the task has a recorded merge into an integration branch at most <see cref="WindowDays"/> days before <paramref name="now"/>.</summary>
    private bool MergedWithinWindow(SqliteConnection connection, string workItemId, DateTimeOffset now)
    {
        var merges = Db.Query(connection, r => Db.ParseStamp(r.GetString(0)),
            "SELECT merged_at FROM pool_integration_merges WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId));
        return merges.Any(at => now - at <= TimeSpan.FromDays(WindowDays));
    }

    /// <summary>The distinct task ids a text names as <c>#id</c>, in order of appearance.</summary>
    public static IReadOnlyList<string> NamedTasks(string? title, string? body) =>
        TaskReference().Matches($"{title}\n{body}")
            .Select(m => m.Groups[1].Value.TrimStart('0'))
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>The number of links per task (a task without links is not in it).</summary>
    public IReadOnlyDictionary<string, int> Counts()
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => (Id: r.GetString(0), Count: r.GetInt32(1)),
                "SELECT work_item_id, COUNT(*) FROM regression_links WHERE project_key = $k GROUP BY work_item_id", ("$k", projectKey))
            .ToDictionary(x => x.Id, x => x.Count, StringComparer.Ordinal);
    }

    /// <summary>The number of links of one task, 0 for a task without links.</summary>
    public int CountFor(string workItemId)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => r.GetInt32(0),
            "SELECT COUNT(*) FROM regression_links WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId)).Single();
    }

    /// <summary>The number of links of the project.</summary>
    public int Total()
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => r.GetInt32(0),
            "SELECT COUNT(*) FROM regression_links WHERE project_key = $k", ("$k", projectKey)).Single();
    }

    [GeneratedRegex(@"(?<![\w&])#(\d+)(?!\w)")]
    private static partial Regex TaskReference();
}
