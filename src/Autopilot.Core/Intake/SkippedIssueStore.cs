using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Intake;

/// <summary>An open issue the intake skipped for having no configured label, as the Inbox card shows it.</summary>
public sealed record SkippedIssue(string Repository, GitHubIssue Issue, string State, DateTimeOffset ShownAt);

/// <summary>
/// ADR 0279. The open GitHub issues the intake skipped for having no configured label (table <c>skipped_issues</c>). A new one is
/// stored once, so its Inbox card shows once; Ignore and Import end the card for good. The intake never imports such an issue by
/// itself: only <see cref="Import"/>, called by a person's click, does, through <see cref="LocalTaskService.Import"/>.
/// </summary>
public sealed class SkippedIssueStore(Workspace.Workspace workspace, string projectKey)
{
    public const string Shown = "shown";
    public const string Ignored = "ignored";
    public const string Imported = "imported";

    /// <summary>The issue is no longer open and unlabelled on GitHub: no card, until it is open and unlabelled again (ADR 0297).</summary>
    public const string Closed = "closed";

    /// <summary>Remembers the issue as shown. True when it is new (no card was made for it before), false when it is already known.</summary>
    public bool Record(string repository, GitHubIssue issue, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(issue);
        using var connection = workspace.Open();
        return Db.Execute(connection,
            "INSERT OR IGNORE INTO skipped_issues (project_key, repository, number, title, body, url, labels, author, author_is_bot, state, shown_at) "
            + "VALUES ($k, $r, $n, $t, $b, $u, $l, $a, $bot, $s, $at)",
            ("$k", projectKey), ("$r", repository.Trim()), ("$n", issue.Number), ("$t", issue.Title), ("$b", issue.Body), ("$u", issue.Url),
            ("$l", string.Join('\n', issue.Labels)), ("$a", issue.Author), ("$bot", issue.AuthorIsBot ? 1 : 0), ("$s", Shown), ("$at", Db.Stamp(now))) > 0;
    }

    /// <summary>
    /// ADR 0297. Brings the cards in line with the open unlabelled issues one intake run read. A new issue gets a card; a waiting
    /// card shows the issue's current text; a closed card whose issue is open again shows again; an ignored or imported issue never
    /// does. When <paramref name="complete"/> is true a waiting card whose issue is not in <paramref name="open"/> (closed, or
    /// labelled and imported) is closed. Returns the numbers of the cards that wait.
    /// </summary>
    public IReadOnlyList<int> Sync(string repository, IReadOnlyList<GitHubIssue> open, bool complete, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(open);
        var issues = open.Where(i => i.Number > 0).ToList();
        foreach (var issue in issues)
        {
            if (!Record(repository, issue, now))
            {
                Refresh(repository, issue);
            }
        }

        if (complete)
        {
            var numbers = issues.Select(i => i.Number).ToHashSet();
            foreach (var gone in Pending(repository).Where(s => !numbers.Contains(s.Issue.Number)))
            {
                Change(repository, gone.Issue.Number, Closed);
            }
        }

        return [.. issues.Where(i => Get(repository, i.Number)?.State == Shown).Select(i => i.Number).Order()];
    }

    private void Refresh(string repository, GitHubIssue issue)
    {
        using var connection = workspace.Open();
        Db.Execute(connection,
            "UPDATE skipped_issues SET title = $t, body = $b, url = $u, labels = $l, author = $a, author_is_bot = $bot, state = $s "
            + "WHERE project_key = $k AND repository = $r COLLATE NOCASE AND number = $n AND state IN ($s, $c)",
            ("$t", issue.Title), ("$b", issue.Body), ("$u", issue.Url), ("$l", string.Join('\n', issue.Labels)), ("$a", issue.Author), ("$bot", issue.AuthorIsBot ? 1 : 0),
            ("$s", Shown), ("$c", Closed), ("$k", projectKey), ("$r", repository.Trim()), ("$n", issue.Number));
    }

    /// <summary>The cards that wait for a person: shown and neither ignored nor imported, oldest first.</summary>
    public IReadOnlyList<SkippedIssue> Pending(string repository)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, Read, Select + " AND state = $s ORDER BY shown_at, number", ("$k", projectKey), ("$r", repository.Trim()), ("$s", Shown));
    }

    public SkippedIssue? Get(string repository, int number)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, Read, Select + " AND number = $n", ("$k", projectKey), ("$r", repository.Trim()), ("$n", number)).FirstOrDefault();
    }

    /// <summary>A person said no: the card goes and no later run shows the issue again. False when there is no waiting card.</summary>
    public bool Ignore(string repository, int number) => Change(repository, number, Ignored);

    /// <summary>
    /// A person's click: the issue becomes a task like a normal intake import (the same external id, labels and sanitised text),
    /// and a second click makes no second task. Null when there is no waiting card for the issue.
    /// </summary>
    public (LocalTask Task, ImportOutcome Outcome)? Import(LocalTaskService tasks, string repository, int number, GitHubIssue? live = null)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        if (Get(repository, number) is not { State: Shown } card)
        {
            return null;
        }

        var externalId = GitHubIntakeService.ExternalId(card.Repository, number);
        var known = tasks.FindByExternalId(externalId) ?? tasks.FindByIssueLink(card.Repository, number);
        // The text as GitHub has it now (ADR 0297); the stored copy only when it could not be read.
        var source = live is { Number: > 0 } && live.Number == number ? live : card.Issue;
        var result = known is not null ? (known, ImportOutcome.Unchanged) : tasks.Import(GitHubIntakeService.ToImport(card.Repository, source, externalId));
        Change(repository, number, Imported);
        return result;
    }

    private bool Change(string repository, int number, string state)
    {
        using var connection = workspace.Open();
        return Db.Execute(connection, "UPDATE skipped_issues SET state = $s WHERE project_key = $k AND repository = $r COLLATE NOCASE AND number = $n AND state = $w",
            ("$s", state), ("$k", projectKey), ("$r", repository.Trim()), ("$n", number), ("$w", Shown)) > 0;
    }

    private const string Select = "SELECT repository, number, title, body, url, labels, author, author_is_bot, state, shown_at FROM skipped_issues WHERE project_key = $k AND repository = $r COLLATE NOCASE";

    private static SkippedIssue Read(Microsoft.Data.Sqlite.SqliteDataReader r) =>
        new(r.GetString(0),
            new GitHubIssue(r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(5).Length == 0 ? [] : r.GetString(5).Split('\n'), r.GetString(4),
                r.IsDBNull(6) ? null : r.GetString(6), r.GetInt32(7) != 0),
            r.GetString(8), DateTimeOffset.Parse(r.GetString(9), System.Globalization.CultureInfo.InvariantCulture));
}
