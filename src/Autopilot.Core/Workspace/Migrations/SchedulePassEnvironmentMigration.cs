using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Workspace;

/// <summary>
/// Migration 050: the column <c>pass_environment</c> of <c>prompt_schedules</c>. It holds the names of the extra
/// environment variables one schedule passes to its own agent run, as a JSON list like <c>allowed_commands</c>: only
/// names, never a value. It is NULL for every schedule that exists already, and then the run gets the same environment
/// as before. A code step, not a script, because a database that is put back to an older version number runs it again
/// over a column that exists, as in migration 042.
/// </summary>
internal static class SchedulePassEnvironmentMigration
{
    public const int Version = 50;
    public const string Name = "050-schedule-pass-environment";

    public static void Apply(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var find = connection.CreateCommand();
        find.Transaction = transaction;
        find.CommandText = "SELECT COUNT(*) FROM pragma_table_info('prompt_schedules') WHERE name = 'pass_environment'";
        if (Convert.ToInt64(find.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0)
        {
            return;
        }

        using var add = connection.CreateCommand();
        add.Transaction = transaction;
        add.CommandText = "ALTER TABLE prompt_schedules ADD COLUMN pass_environment TEXT NULL";
        add.ExecuteNonQuery();
    }
}
