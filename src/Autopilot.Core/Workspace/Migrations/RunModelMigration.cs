using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Workspace;

/// <summary>
/// Migration 042: the run model of the pool (ADR 0202). Adds the attempt number, the pool run and the end reason to
/// <c>pipeline_runs</c>, and the index by task. Written as a code step, not as a script, because a database that is put
/// back to an older version number (a test, a restore) runs it again over columns that exist: each column is looked up
/// in <c>pragma table_info</c> first, as in migration 040.
/// </summary>
internal static class RunModelMigration
{
    public const int Version = 42;
    public const string Name = "042-run-model";

    private static readonly (string Column, string Type)[] Columns =
    [
        ("attempt", "INTEGER NULL"),
        ("pool_run_id", "TEXT NULL"),
        ("ended_reason", "TEXT NULL"),
    ];

    public static void Apply(SqliteConnection connection, SqliteTransaction transaction)
    {
        foreach (var (column, type) in Columns)
        {
            if (!HasColumn(connection, transaction, column))
            {
                Run(connection, transaction, $"ALTER TABLE pipeline_runs ADD COLUMN {column} {type}");
            }
        }

        Run(connection, transaction, "CREATE INDEX IF NOT EXISTS ix_pipeline_runs_task ON pipeline_runs (project_key, task_id, created_at)");
    }

    private static void Run(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static bool HasColumn(SqliteConnection connection, SqliteTransaction transaction, string column)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('pipeline_runs') WHERE name = $c";
        command.Parameters.AddWithValue("$c", column);
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }
}
