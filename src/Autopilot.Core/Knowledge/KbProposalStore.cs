using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Knowledge;

/// <summary>Stores knowledge base proposals in the workspace database. It never reads or writes knowledge base files.</summary>
public sealed class KbProposalStore(Ws workspace, string projectKey, Func<DateTimeOffset>? now = null)
{
    private const string Columns = "id, kind, target_path, content, reason, source_task_ids, status, created_at, decided_at, rewrite_reason, keeper_prompt_version";
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.UtcNow);

    /// <summary>
    /// Adds a pending proposal; returns null when an equal one was rejected before or is still pending.
    /// <paramref name="rewriteReason"/> marks it "needs a rewrite" (it cannot apply to the files as they are).
    /// </summary>
    public KbProposal? Add(KbProposal proposal, string? rewriteReason = null)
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
            "INSERT INTO kb_proposals (project_key, kind, target_path, content, reason, source_task_ids, status, fingerprint, content_hash, created_at, rewrite_reason, keeper_prompt_version) VALUES ($p, $k, $t, $c, $r, $s, 'pending', $f, $h, $at, $w, $v)",
            ("$p", projectKey), ("$k", proposal.Kind.ToString()), ("$t", proposal.TargetPath), ("$c", proposal.Content), ("$r", proposal.Reason),
            ("$s", string.Join('\n', proposal.SourceTaskIds)), ("$f", fingerprint), ("$h", proposal.ContentHash), ("$at", Db.Stamp(created)), ("$w", string.IsNullOrWhiteSpace(rewriteReason) ? "" : rewriteReason.Trim()), ("$v", proposal.KeeperPromptVersion ?? ""));
        var id = Scalar(connection, "SELECT last_insert_rowid()");
        return proposal with { Id = id, Status = KbProposalStatus.Pending, CreatedAt = created, RewriteReason = string.IsNullOrWhiteSpace(rewriteReason) ? "" : rewriteReason.Trim() };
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

    public bool IsRejected(KbProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        using var connection = workspace.Open();
        return Scalar(connection, "SELECT COUNT(*) FROM kb_rejected_proposals WHERE project_key = $p AND fingerprint = $f", ("$p", projectKey), ("$f", proposal.Fingerprint)) > 0;
    }

    private bool Decide(long id, bool accepted)
    {
        using var connection = workspace.Open();
        using var transaction = Autopilot.Core.Workspace.Workspace.BeginWrite(connection);
        var stamp = Db.Stamp(_now());
        using (var update = Db.Command(connection, "UPDATE kb_proposals SET status = $s, decided_at = $at WHERE project_key = $p AND id = $i AND status = 'pending'",
            ("$s", accepted ? "accepted" : "rejected"), ("$at", stamp), ("$p", projectKey), ("$i", id)))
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
        };

    /// <summary>Accepted, rejected and pending proposals per keeper prompt version (empty version: person or older); versions in first-seen order.</summary>
    public IReadOnlyList<KeeperVersionStats> KeeperStats() =>
        List().GroupBy(p => p.KeeperPromptVersion).Select(g => new KeeperVersionStats(
            g.Key,
            g.Count(p => p.Status == KbProposalStatus.Accepted),
            g.Count(p => p.Status == KbProposalStatus.Rejected),
            g.Count(p => p.Status == KbProposalStatus.Pending))).ToList();
}
