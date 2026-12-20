using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Workspace;

/// <summary>
/// Migration 040: adds the columns that the stores added to their tables after the first version, to a workspace whose
/// table was made by an older build (ADR 0201). SQLite has no "ADD COLUMN IF NOT EXISTS", so each column is looked up in
/// <c>pragma table_info</c> first; a database that already has it is left as it is, with its rows. A table made by
/// migration 039 already has every column. It also renames the old step ids in the run tables (<see cref="StepIdRename"/>),
/// which the stores used to do each time they opened the database.
/// </summary>
internal static class StoreColumnsMigration
{
    public const int Version = 40;
    public const string Name = "040-store-columns";

    private static readonly (string Table, string Column, string Type)[] Columns =
    [
        ("pool_decisions", "outside_pool", "INTEGER NULL"),
        ("pool_put_back_undo", "code", "TEXT NULL"),
        ("pool_task_waits", "kind", "TEXT NULL"),
        ("agent_runs", "outcome", "TEXT NULL"),
        ("agent_runs", "details", "TEXT NULL"),
        ("agent_runs", "usage_reported", "INTEGER NULL"),
        ("agent_runs", "context_tokens", "INTEGER NULL"),
        ("agent_runs", "slice", "INTEGER NULL"),
        ("agent_runs", "sign_in", "TEXT NULL"),
        ("agent_runs", "process", "TEXT NULL"),
        ("runs", "pull_request", "TEXT NULL"),
        ("runs", "gated_head", "TEXT NULL"),
        ("runs", "decision_source", "TEXT NULL"),
        ("prompt_schedules", "why", "TEXT NULL"),
        ("prompt_schedules", "next_step", "TEXT NULL"),
        ("prompt_schedules", "event_kind", "TEXT NULL"),
        ("prompt_schedules", "event_label", "TEXT NULL"),
        ("prompt_schedules", "ran_at", "TEXT NULL"),
        ("prompt_schedules", "kind", "TEXT NULL"),
        ("prompt_schedules", "every_minutes", "INTEGER NULL"),
        ("prompt_schedules", "event_source", "TEXT NULL"),
        ("prompt_schedules", "event_reason", "TEXT NULL"),
        ("prompt_schedules", "allowed_commands", "TEXT NULL"),
        ("prompt_runs", "once_key", "TEXT NULL"),
    ];

    public static void Apply(SqliteConnection connection, SqliteTransaction transaction)
    {
        foreach (var (table, column, type) in Columns)
        {
            if (!HasColumn(connection, transaction, table, column))
            {
                using var alter = connection.CreateCommand();
                alter.Transaction = transaction;
                alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {type}";
                alter.ExecuteNonQuery();
            }
        }

        StepIdRename.Apply(connection, transaction);
    }

    private static bool HasColumn(SqliteConnection connection, SqliteTransaction transaction, string table, string column)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info($t) WHERE name = $c";
        command.Parameters.AddWithValue("$t", table);
        command.Parameters.AddWithValue("$c", column);
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }
}
