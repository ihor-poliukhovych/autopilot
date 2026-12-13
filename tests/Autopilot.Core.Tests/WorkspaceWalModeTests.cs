using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>
/// The workspace database as production opens it. The test projects keep journals in memory (D-099); this test switches
/// that off for the whole test host while it runs, so it runs alone: a test that opened a database in that moment got
/// the other journal mode and could meet "database is locked".
/// </summary>
[Collection(ProcessStateCollection.Name)]
public sealed class WorkspaceWalModeTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_temp, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void The_workspace_database_runs_in_wal_mode_with_a_busy_timeout()
    {
        var was = Autopilot.Core.Workspace.SqliteJournal.InMemory;
        Autopilot.Core.Workspace.SqliteJournal.InMemory = false;
        try
        {
            var workspace = new Ws(Path.Combine(_temp, "ws"));
            using var connection = workspace.Open();
            using var mode = connection.CreateCommand();
            mode.CommandText = "PRAGMA journal_mode";
            Assert.Equal("wal", mode.ExecuteScalar());
            using var timeout = connection.CreateCommand();
            timeout.CommandText = "PRAGMA busy_timeout";
            Assert.Equal(30000L, timeout.ExecuteScalar());
            Assert.Equal(30, connection.DefaultTimeout);
        }
        finally
        {
            Autopilot.Core.Workspace.SqliteJournal.InMemory = was;
        }
    }
}
