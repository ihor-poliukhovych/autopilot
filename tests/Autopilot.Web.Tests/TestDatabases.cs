using System.Runtime.CompilerServices;

namespace Autopilot.Web.Tests;

internal static class TestDatabases
{
    /// <summary>Test databases keep their journal in memory: no journal file for the antivirus to scan per write (D-099).</summary>
#pragma warning disable CA2255 // A test assembly sets process state for all its tests before the first one runs.
    [ModuleInitializer]
    internal static void KeepJournalsInMemory()
    {
        Autopilot.Core.Workspace.SqliteJournal.InMemory = true;
        Autopilot.Core.Workspace.WorkspaceHistory.Enabled = false; // the settings history has its own tests (they switch it on)
        // Every test host watches its config files; polling uses no inotify instance, so a busy machine cannot run out of them.
        Environment.SetEnvironmentVariable("DOTNET_USE_POLLING_FILE_WATCHER", "1");
    }
#pragma warning restore CA2255
}
