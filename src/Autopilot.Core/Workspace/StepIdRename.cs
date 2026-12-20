using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Workspace;

/// <summary>
/// Rewrites the old step ids, run states and agent run roles stored in the tables the stores create themselves
/// (issue 429): <c>agent_runs.role</c>, <c>pipeline_runs.state</c> and <c>pipeline_run_events.from_state/to_state</c>.
/// The numbered migration 037 does the tables it can reach; migration 040 does these ones, once. Idempotent: every statement matches only an old value, so a
/// second run changes nothing. A table that does not exist yet is skipped.
/// </summary>
public static class StepIdRename
{
    private static readonly (string Table, string Column, string Old, string New)[] Renames =
    [
        ("agent_runs", "role", "implementer", "builder"),
        ("agent_runs", "role", "gate", "approve"),
        ("agent_runs", "role", "gate-wait", "approve-wait"),
        ("agent_runs", "role", "publish", "draft-pr"),
        ("pipeline_runs", "state", "Qualifying", "Triaging"),
        ("pipeline_runs", "state", "Qualified", "Triaged"),
        ("pipeline_runs", "state", "Implementing", "Building"),
        ("pipeline_runs", "state", "Implemented", "Built"),
        ("pipeline_run_events", "from_state", "Qualifying", "Triaging"),
        ("pipeline_run_events", "from_state", "Qualified", "Triaged"),
        ("pipeline_run_events", "from_state", "Implementing", "Building"),
        ("pipeline_run_events", "from_state", "Implemented", "Built"),
        ("pipeline_run_events", "to_state", "Qualifying", "Triaging"),
        ("pipeline_run_events", "to_state", "Qualified", "Triaged"),
        ("pipeline_run_events", "to_state", "Implementing", "Building"),
        ("pipeline_run_events", "to_state", "Implemented", "Built"),
    ];

    /// <summary>Renames the old values in the run tables that exist on this connection.</summary>
    public static void Apply(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var existing = new HashSet<string>(StringComparer.Ordinal);
        using (var tables = Db.Command(connection, "SELECT name FROM sqlite_master WHERE type = 'table'"))
        {
            tables.Transaction = transaction;
            using var reader = tables.ExecuteReader();
            while (reader.Read())
            {
                existing.Add(reader.GetString(0));
            }
        }

        foreach (var (table, column, old, @new) in Renames)
        {
            if (existing.Contains(table))
            {
                using var update = Db.Command(connection, $"UPDATE {table} SET {column} = $new WHERE {column} = $old", ("$new", @new), ("$old", old));
                update.Transaction = transaction;
                update.ExecuteNonQuery();
            }
        }
    }
}
