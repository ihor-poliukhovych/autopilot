using Autopilot.Core.Workspace;

namespace Autopilot.Core.Pool;

/// <summary>How a pool run ended.</summary>
public enum PoolRunEnd
{
    Done,
    Stopped,
    Paused,
    Failed,
}

/// <summary>A finished pool run as kept in the history.</summary>
public sealed record PoolRunHistoryRecord(
    string RunId,
    string ProjectKey,
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt,
    PoolRunEnd EndState,
    string? IntegrationBranch,
    string? FinalPrUrl,
    int Done,
    int Rejected,
    int Parked,
    int NeedsHuman,
    int AgentRuns,
    double? WeeklyLimitShare,
    string Report);

/// <summary>Writes and reads the history of finished pool runs (table <c>pool_run_history</c>). Rows are only ever added.</summary>
public sealed class PoolRunHistoryStore(Workspace.Workspace workspace)
{
    private const string Columns = "run_id, project_key, started_at, finished_at, end_state, integration_branch, final_pr_url, done_count, rejected_count, parked_count, needs_human_count, agent_runs, weekly_limit_share, report";

    /// <summary>Adds the record of one run. A run that is already recorded stays as it was.</summary>
    public void Add(PoolRunHistoryRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        using var connection = workspace.Open();
        Db.Execute(connection,
            $"INSERT OR IGNORE INTO pool_run_history ({Columns}) VALUES ($id, $p, $s, $f, $e, $b, $u, $d, $rj, $pk, $nh, $a, $w, $rp)",
            ("$id", record.RunId), ("$p", record.ProjectKey), ("$s", Db.Stamp(record.StartedAt)), ("$f", Db.Stamp(record.FinishedAt)),
            ("$e", record.EndState.ToString()), ("$b", record.IntegrationBranch), ("$u", record.FinalPrUrl),
            ("$d", record.Done), ("$rj", record.Rejected), ("$pk", record.Parked), ("$nh", record.NeedsHuman),
            ("$a", record.AgentRuns), ("$w", record.WeeklyLimitShare), ("$rp", record.Report));
        Sync.TaskEventLog.For(workspace, record.ProjectKey).RecordProject(Sync.TaskEventNames.PoolRunFinished, record.RunId,
            e => e with { Result = $"{record.EndState}, {record.Done} done, {record.Parked} parked", PullRequest = record.FinalPrUrl, IntegrationBranch = record.IntegrationBranch },
            record.FinishedAt);
    }

    /// <summary>The runs of a project, newest first.</summary>
    public IReadOnlyList<PoolRunHistoryRecord> List(string projectKey)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, Read, $"SELECT {Columns} FROM pool_run_history WHERE project_key = $p ORDER BY finished_at DESC, rowid DESC", ("$p", projectKey));
    }

    public PoolRunHistoryRecord? Get(string projectKey, string runId)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, Read, $"SELECT {Columns} FROM pool_run_history WHERE project_key = $p AND run_id = $id", ("$p", projectKey), ("$id", runId)).FirstOrDefault();
    }

    private static PoolRunHistoryRecord Read(Microsoft.Data.Sqlite.SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), Db.ParseStamp(r.GetString(2)), Db.ParseStamp(r.GetString(3)),
        Enum.Parse<PoolRunEnd>(r.GetString(4)), Db.StringOrNull(r, 5), Db.StringOrNull(r, 6),
        r.GetInt32(7), r.GetInt32(8), r.GetInt32(9), r.GetInt32(10), r.GetInt32(11),
        r.IsDBNull(12) ? null : r.GetDouble(12), r.GetString(13));
}
