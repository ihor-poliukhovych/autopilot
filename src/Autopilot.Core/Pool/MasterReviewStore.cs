using Autopilot.Core.Workspace;

namespace Autopilot.Core.Pool;

/// <summary>What a review left on a question that stays in the Inbox (#843).</summary>
public static class MasterReviewOutcomes
{
    /// <summary>The master must not answer it (always-ask, stayHuman, the safety net, the park reason).</summary>
    public const string LeftToYou = "left-to-you";

    /// <summary>The decision limit holds it.</summary>
    public const string Held = "held";

    /// <summary>The review ended before the question: a limit was used up or the master could not run.</summary>
    public const string NotRun = "not-run";
}

/// <summary>Why a question stayed with a person after a review.</summary>
public sealed record MasterReviewNote(string WorkItemId, string Outcome, string Reason, DateTimeOffset At);

/// <summary>The progress of the review of a project: running or last run.</summary>
public sealed record MasterReviewProgress(bool Running, int Done, int Total, string? CurrentId, string? Summary, DateTimeOffset? EndedAt);

/// <summary>
/// What the review of Inbox questions outside the pool keeps in the workspace database: one review per project at a
/// time (the lock and the progress), a note per task for a question left to a person, and the triage verdict saved with
/// a decision so that Undo can restore the question (#843).
/// </summary>
public sealed class MasterReviewStore(Workspace.Workspace workspace, string projectKey, Func<int, bool>? isProcessAlive = null, TimeProvider? clock = null)
{
    /// <summary>A review that has not reported for this long is dead.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(45);

    private readonly Func<int, bool> _isAlive = isProcessAlive ?? ProjectRunLock.IsAlive;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>
    /// Takes the review of this project. False while another one runs. <paramref name="token"/> is the claim a web start
    /// made before it launched the process: that process takes it over.
    /// </summary>
    public bool TryBegin(string token, int pid, int total, DateTimeOffset now)
    {
        using var connection = Open();
        Db.Execute(connection, "BEGIN IMMEDIATE");
        try
        {
            var row = ReadRow(connection);
            if (row is { Ended: false } held && !IsDead(held, now) && held.Token != token)
            {
                Db.Execute(connection, "ROLLBACK");
                return false;
            }

            Db.Execute(connection, "DELETE FROM pool_master_reviews WHERE project_key = $k", ("$k", projectKey));
            Db.Execute(connection,
                "INSERT INTO pool_master_reviews (project_key, token, pid, started_at, updated_at, total, done) VALUES ($k, $t, $p, $s, $s, $n, 0)",
                ("$k", projectKey), ("$t", token), ("$p", pid), ("$s", Db.Stamp(now)), ("$n", total));
            Db.Execute(connection, "COMMIT");
            return true;
        }
        catch
        {
            Db.Execute(connection, "ROLLBACK");
            throw;
        }
    }

    /// <summary>Sets the process that runs a review a web start claimed.</summary>
    public void SetPid(string token, int pid)
    {
        using var connection = Open();
        Db.Execute(connection, "UPDATE pool_master_reviews SET pid = $p WHERE project_key = $k AND token = $t AND ended_at IS NULL", ("$p", pid), ("$k", projectKey), ("$t", token));
    }

    public void Progress(string token, int done, string? currentId, DateTimeOffset now, int? total = null)
    {
        using var connection = Open();
        Db.Execute(connection,
            "UPDATE pool_master_reviews SET done = $d, current_id = $c, updated_at = $u, total = COALESCE($n, total) WHERE project_key = $k AND token = $t AND ended_at IS NULL",
            ("$d", done), ("$c", currentId), ("$u", Db.Stamp(now)), ("$n", total), ("$k", projectKey), ("$t", token));
    }

    public void End(string token, string summary, DateTimeOffset now)
    {
        using var connection = Open();
        Db.Execute(connection,
            "UPDATE pool_master_reviews SET ended_at = $e, updated_at = $e, current_id = NULL, summary = $s WHERE project_key = $k AND token = $t",
            ("$e", Db.Stamp(now)), ("$s", summary), ("$k", projectKey), ("$t", token));
    }

    /// <summary>The review that runs now or ran last; null when there never was one.</summary>
    public MasterReviewProgress? Current()
    {
        using var connection = Open();
        if (ReadRow(connection) is not { } row)
        {
            return null;
        }

        var running = !row.Ended && !IsDead(row, _clock.GetUtcNow());
        return new MasterReviewProgress(running, row.Done, row.Total, running ? row.CurrentId : null, row.Summary, row.EndedAt);
    }

    private bool IsDead(Row row, DateTimeOffset now) =>
        now - row.UpdatedAt > StaleAfter || (row.Pid > 0 && !_isAlive(row.Pid));

    private sealed record Row(string Token, int Pid, DateTimeOffset UpdatedAt, DateTimeOffset? EndedAt, int Total, int Done, string? CurrentId, string? Summary)
    {
        public bool Ended => EndedAt is not null;
    }

    // The tables and the column are made here, not by a migration: a new migration would stop older binaries from
    // opening the workspace, and a parallel task would clash on its number.
    private Microsoft.Data.Sqlite.SqliteConnection Open()
    {
        var connection = workspace.Open();
        Db.Execute(connection, """
            CREATE TABLE IF NOT EXISTS pool_outside_triage (
                project_key TEXT NOT NULL,
                decision_id INTEGER NOT NULL,
                triage_json TEXT NOT NULL,
                PRIMARY KEY (project_key, decision_id)
            )
            """);
        Db.Execute(connection, """
            CREATE TABLE IF NOT EXISTS pool_master_review_notes (
                project_key  TEXT NOT NULL,
                work_item_id TEXT NOT NULL,
                outcome      TEXT NOT NULL,
                reason       TEXT NOT NULL,
                at           TEXT NOT NULL,
                PRIMARY KEY (project_key, work_item_id)
            )
            """);
        Db.Execute(connection, """
            CREATE TABLE IF NOT EXISTS pool_master_reviews (
                project_key TEXT NOT NULL PRIMARY KEY,
                token       TEXT NOT NULL,
                pid         INTEGER NOT NULL,
                started_at  TEXT NOT NULL,
                updated_at  TEXT NOT NULL,
                ended_at    TEXT NULL,
                total       INTEGER NOT NULL,
                done        INTEGER NOT NULL,
                current_id  TEXT NULL,
                summary     TEXT NULL
            )
            """);
        EnsureDecisionColumn(connection);
        return connection;
    }

    /// <summary>Adds <c>pool_decisions.outside_pool</c> when the workspace does not have it yet.</summary>
    internal static void EnsureDecisionColumn(Microsoft.Data.Sqlite.SqliteConnection connection)
    {
        if (Db.Query(connection, r => r.GetInt32(0), "SELECT COUNT(*) FROM pragma_table_info('pool_decisions') WHERE name = 'outside_pool'").FirstOrDefault() == 0)
        {
            try
            {
                Db.Execute(connection, "ALTER TABLE pool_decisions ADD COLUMN outside_pool INTEGER NULL");
            }
            catch (Microsoft.Data.Sqlite.SqliteException e) when (e.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
            {
                // Another process added it between the check and the change.
            }
        }
    }

    private Row? ReadRow(Microsoft.Data.Sqlite.SqliteConnection connection) =>
        Db.Query(connection,
            r => new Row(r.GetString(0), r.GetInt32(1), Db.ParseStamp(r.GetString(2)), Db.ParseStampOrNull(r, 3), r.GetInt32(4), r.GetInt32(5), Db.StringOrNull(r, 6), Db.StringOrNull(r, 7)),
            "SELECT token, pid, updated_at, ended_at, total, done, current_id, summary FROM pool_master_reviews WHERE project_key = $k", ("$k", projectKey)).FirstOrDefault();

    // ---------- notes ----------

    public void SetNote(string workItemId, string outcome, string reason, DateTimeOffset at)
    {
        using var connection = Open();
        Db.Execute(connection,
            "INSERT INTO pool_master_review_notes (project_key, work_item_id, outcome, reason, at) VALUES ($k, $i, $o, $r, $t) "
            + "ON CONFLICT (project_key, work_item_id) DO UPDATE SET outcome = $o, reason = $r, at = $t",
            ("$k", projectKey), ("$i", workItemId), ("$o", outcome), ("$r", reason), ("$t", Db.Stamp(at)));
    }

    public void ClearNote(string workItemId)
    {
        using var connection = Open();
        Db.Execute(connection, "DELETE FROM pool_master_review_notes WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId));
    }

    public IReadOnlyList<MasterReviewNote> Notes()
    {
        using var connection = Open();
        return Db.Query(connection, r => new MasterReviewNote(r.GetString(0), r.GetString(1), r.GetString(2), Db.ParseStamp(r.GetString(3))),
            "SELECT work_item_id, outcome, reason, at FROM pool_master_review_notes WHERE project_key = $k", ("$k", projectKey));
    }

    /// <summary>The note of a task, unless the task's triage verdict is newer than the note.</summary>
    public static MasterReviewNote? Live(IReadOnlyDictionary<string, MasterReviewNote> notes, string id, DateTimeOffset triagedAt) =>
        notes.TryGetValue(id, out var note) && note.At >= triagedAt ? note : null;

    // ---------- the verdict saved with a decision ----------

    public void SaveTriage(long decisionId, string json)
    {
        using var connection = Open();
        Db.Execute(connection,
            "INSERT OR REPLACE INTO pool_outside_triage (project_key, decision_id, triage_json) VALUES ($k, $d, $j)",
            ("$k", projectKey), ("$d", decisionId), ("$j", json));
    }

    public string? Triage(long decisionId)
    {
        using var connection = Open();
        return Db.Query(connection, r => r.GetString(0),
            "SELECT triage_json FROM pool_outside_triage WHERE project_key = $k AND decision_id = $d", ("$k", projectKey), ("$d", decisionId)).FirstOrDefault();
    }
}
