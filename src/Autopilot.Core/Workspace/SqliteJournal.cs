using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Workspace;

/// <summary>
/// Where SQLite keeps the journal of a transaction. Autopilot uses SQLite's default: a journal file next to the
/// database, created and deleted by every write. Only the test projects turn <see cref="InMemory"/> on (D-101): a test
/// database is thrown away after the test, and on Windows the antivirus scans each journal file when it is closed.
/// </summary>
internal static class SqliteJournal
{
    /// <summary>When true, every connection opened by Autopilot keeps its journal in memory. Never set in production.</summary>
    public static bool InMemory { get; set; }

    /// <summary>Applies the journal mode to an open connection.</summary>
    public static void Apply(SqliteConnection connection)
    {
        if (!InMemory)
        {
            return;
        }

        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=MEMORY";
        command.ExecuteNonQuery();
    }
}
