using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Knowledge;

/// <summary>Stores knowledge base proposals in the workspace database. It never reads or writes knowledge base files.</summary>
public sealed class KbProposalStore(Ws workspace, string projectKey, Func<DateTimeOffset>? now = null)
{
    private const string Columns = "id, kind, target_path, content, reason, source_task_ids, status, created_at, decided_at, rewrite_reason, keeper_prompt_version, base_commit, revision, edited";
    private readonly Func<DateTimeOffset> _now = now ?? (() => TimeProvider.System.GetUtcNow());

    /// <summary>
    /// Adds a pending proposal; returns null when an equal one was rejected before or is still pending.
    /// <paramref name="rewriteReason"/> marks it "needs a rewrite" (it cannot apply to the files as they are).
    /// </summary>
    public KbProposal? Add(KbProposal proposal, string? rewriteReason = null, string? baseCommit = null)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        using var connection = workspace.Open();
        var fingerprint = proposal.Fingerprint;
        if (Scalar(connection, "SELECT COUNT(*) FROM kb_rejected_proposals WHERE project_key = $p AND fingerprint = $f", ("$p", projectKey), ("$f", fingerprint)) > 0
            || Scalar(connection, "SELECT COUNT(*) FROM kb_proposals WHERE project_key = $p AND fingerprint = $f AND status = 'pending'", ("$p", projectKey), ("$f", fingerprint)) > 0)
        {
            return null;
        }

        var created = _now();
        Db.Execute(
            connection,
            "INSERT INTO kb_proposals (project_key, kind, target_path, content, reason, source_task_ids, status, fingerprint, content_hash, created_at, rewrite_reason, keeper_prompt_version, base_commit) VALUES ($p, $k, $t, $c, $r, $s, 'pending', $f, $h, $at, $w, $v, $b)",
            ("$p", projectKey), ("$k", proposal.Kind.ToString()), ("$t", proposal.TargetPath), ("$c", proposal.Content), ("$r", proposal.Reason),
            ("$s", string.Join('\n', proposal.SourceTaskIds)), ("$f", fingerprint), ("$h", proposal.ContentHash), ("$at", Db.Stamp(created)), ("$w", string.IsNullOrWhiteSpace(rewriteReason) ? "" : rewriteReason.Trim()), ("$v", proposal.KeeperPromptVersion ?? ""), ("$b", (baseCommit ?? proposal.BaseCommit ?? "").Trim()));
        var id = Scalar(connection, "SELECT last_insert_rowid()");
        return proposal with { Id = id, Status = KbProposalStatus.Pending, CreatedAt = created, RewriteReason = string.IsNullOrWhiteSpace(rewriteReason) ? "" : rewriteReason.Trim(), BaseCommit = (baseCommit ?? proposal.BaseCommit ?? "").Trim() };
    }

    public IReadOnlyList<KbProposal> List(KbProposalStatus? status = null)
    {
        using var connection = workspace.Open();
        return status is null
            ? Db.Query(connection, Read, $"SELECT {Columns} FROM kb_proposals WHERE project_key = $p ORDER BY id", ("$p", projectKey))
            : Db.Query(connection, Read, $"SELECT {Columns} FROM kb_proposals WHERE project_key = $p AND status = $s ORDER BY id", ("$p", projectKey), ("$s", status.Value.ToString().ToLowerInvariant()));
    }

    public KbProposal? Get(long id)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, Read, $"SELECT {Columns} FROM kb_proposals WHERE project_key = $p AND id = $i", ("$p", projectKey), ("$i", id)).FirstOrDefault();
    }

    /// <summary>Marks a pending proposal accepted. Applying it to files is not done here.</summary>
    public bool Accept(long id) => Decide(id, accepted: true);

    /// <summary>Marks a pending proposal rejected and records its fingerprint so an equal one is not proposed again.</summary>
    public bool Reject(long id) => Decide(id, accepted: false);

    /// <summary>Turns an accepted proposal into a rejected one (an undo of an automatic accept) and records its fingerprint.</summary>
    public bool Revoke(long id)
    {
        using var connection = workspace.Open();
        using var transaction = Autopilot.Core.Workspace.Workspace.BeginWrite(connection);
        var stamp = Db.Stamp(_now());
        using (var update = Db.Command(connection, "UPDATE kb_proposals SET status = 'rejected', decided_at = $at WHERE project_key = $p AND id = $i AND status = 'accepted'",
            ("$at", stamp), ("$p", projectKey), ("$i", id)))
        {
            update.Transaction = transaction;
            if (update.ExecuteNonQuery() == 0)
            {
                return false;
            }
        }

        using var record = Db.Command(
            connection,
            "INSERT OR IGNORE INTO kb_rejected_proposals (project_key, fingerprint, kind, target_path, content_hash, rejected_at) SELECT project_key, fingerprint, kind, target_path, content_hash, $at FROM kb_proposals WHERE id = $i",
            ("$at", stamp), ("$i", id));
        record.Transaction = transaction;
        record.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    public bool IsRejected(KbProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        using var connection = workspace.Open();
        return Scalar(connection, "SELECT COUNT(*) FROM kb_rejected_proposals WHERE project_key = $p AND fingerprint = $f", ("$p", projectKey), ("$f", proposal.Fingerprint)) > 0;
    }

    /// <summary>
    /// Stores a clean refresh as a new revision of the same proposal: the content becomes <paramref name="newContent"/>, the
    /// old content goes to the history, the rewrite reason is cleared. The fingerprint stays the original one, so a later
    /// reject still blocks the same original text. Returns false when the proposal is not pending.
    /// </summary>
    public bool Refresh(long id, string newContent, string baseCommit)
    {
        using var connection = workspace.Open();
        using var transaction = connection.BeginTransaction();
        var current = Db.Query(connection, Read, $"SELECT {Columns} FROM kb_proposals WHERE project_key = $p AND id = $i AND status = 'pending'", ("$p", projectKey), ("$i", id)).FirstOrDefault();
        if (current is null)
        {
            return false;
        }

        AddHistory(connection, transaction, current, "refresh", "merged", current.Content, baseCommit);
        using var update = Db.Command(connection, "UPDATE kb_proposals SET content = $c, base_commit = $b, revision = revision + 1, rewrite_reason = '' WHERE project_key = $p AND id = $i",
            ("$c", newContent), ("$b", baseCommit ?? ""), ("$p", projectKey), ("$i", id));
        update.Transaction = transaction;
        update.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    /// <summary>Records that a refresh of the current revision ended in a conflict; the content does not change.</summary>
    public void RecordConflict(long id)
    {
        var proposal = Get(id);
        if (proposal is null)
        {
            return;
        }

        using var connection = workspace.Open();
        AddHistory(connection, null, proposal, "refresh", "conflict", "", proposal.BaseCommit);
    }

    /// <summary>Marks a pending proposal accepted through "Edit and accept" and keeps the edited text in the history.</summary>
    public bool AcceptEdited(long id, string text)
    {
        var proposal = Get(id);
        if (proposal is null || !Decide(id, accepted: true, edited: true))
        {
            return false;
        }

        using var connection = workspace.Open();
        AddHistory(connection, null, proposal, "edit-accept", "", text, proposal.BaseCommit);
        return true;
    }

    /// <summary>When the last clean refresh happened, or null.</summary>
    public DateTimeOffset? RefreshedAt(long id)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => Db.ParseStamp(r.GetString(0)),
            "SELECT at FROM kb_proposal_history WHERE project_key = $p AND proposal_id = $i AND event = 'refresh' AND outcome = 'merged' ORDER BY id DESC LIMIT 1",
            ("$p", projectKey), ("$i", id)).Cast<DateTimeOffset?>().FirstOrDefault();
    }

    /// <summary>True when the last refresh of the current revision ended in a conflict.</summary>
    public bool HasConflict(KbProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        using var connection = workspace.Open();
        return Scalar(connection, "SELECT COUNT(*) FROM kb_proposal_history WHERE project_key = $p AND proposal_id = $i AND revision = $r AND event = 'refresh' AND outcome = 'conflict'",
            ("$p", projectKey), ("$i", proposal.Id), ("$r", proposal.Revision)) > 0;
    }

    private void AddHistory(SqliteConnection connection, SqliteTransaction? transaction, KbProposal proposal, string kind, string outcome, string content, string baseCommit)
    {
        using var command = Db.Command(connection,
            "INSERT INTO kb_proposal_history (project_key, proposal_id, revision, event, outcome, content, base_commit, at) VALUES ($p, $i, $r, $e, $o, $c, $b, $at)",
            ("$p", projectKey), ("$i", proposal.Id), ("$r", proposal.Revision), ("$e", kind), ("$o", outcome), ("$c", content), ("$b", baseCommit ?? ""), ("$at", Db.Stamp(_now())));
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }

    private bool Decide(long id, bool accepted, bool edited = false)
    {
        using var connection = workspace.Open();
        using var transaction = Autopilot.Core.Workspace.Workspace.BeginWrite(connection);
        var stamp = Db.Stamp(_now());
        using (var update = Db.Command(connection, "UPDATE kb_proposals SET status = $s, decided_at = $at, edited = $e WHERE project_key = $p AND id = $i AND status = 'pending'",
            ("$s", accepted ? "accepted" : "rejected"), ("$at", stamp), ("$e", edited ? 1 : 0), ("$p", projectKey), ("$i", id)))
        {
            update.Transaction = transaction;
            if (update.ExecuteNonQuery() == 0)
            {
                return false;
            }
        }

        if (!accepted)
        {
            using var record = Db.Command(
                connection,
                "INSERT OR IGNORE INTO kb_rejected_proposals (project_key, fingerprint, kind, target_path, content_hash, rejected_at) SELECT project_key, fingerprint, kind, target_path, content_hash, $at FROM kb_proposals WHERE id = $i",
                ("$at", stamp), ("$i", id));
            record.Transaction = transaction;
            record.ExecuteNonQuery();
        }

        transaction.Commit();
        return true;
    }

    private static long Scalar(SqliteConnection connection, string sql, params (string, object?)[] parameters)
    {
        using var command = Db.Command(connection, sql, parameters);
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static KbProposal Read(SqliteDataReader r) =>
        new(Enum.Parse<KbProposalKind>(r.GetString(1)), r.GetString(2), r.GetString(3), r.GetString(5).Split('\n'), r.GetString(4))
        {
            Id = r.GetInt64(0),
            Status = Enum.Parse<KbProposalStatus>(r.GetString(6), ignoreCase: true),
            CreatedAt = Db.ParseStamp(r.GetString(7)),
            DecidedAt = Db.ParseStampOrNull(r, 8),
            RewriteReason = r.GetString(9),
            KeeperPromptVersion = r.GetString(10),
            BaseCommit = r.GetString(11),
            Revision = r.GetInt32(12),
            Edited = r.GetInt32(13) != 0,
        };

    /// <summary>Accepted, rejected and pending proposals per keeper prompt version (empty version: person or older); versions in first-seen order.</summary>
    public IReadOnlyList<KeeperVersionStats> KeeperStats() =>
        List().GroupBy(p => p.KeeperPromptVersion).Select(g => new KeeperVersionStats(
            g.Key,
            g.Count(p => p.Status == KbProposalStatus.Accepted),
            g.Count(p => p.Status == KbProposalStatus.Rejected),
            g.Count(p => p.Status == KbProposalStatus.Pending))).ToList();
}
