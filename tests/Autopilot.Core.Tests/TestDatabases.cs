using System.Runtime.CompilerServices;

namespace Autopilot.Core.Tests;

internal static class TestDatabases
{
    /// <summary>Test databases keep their journal in memory: no journal file for the antivirus to scan per write (D-101).</summary>
#pragma warning disable CA2255 // A test assembly sets process state for all its tests before the first one runs.
    [ModuleInitializer]
    internal static void KeepJournalsInMemory() => Autopilot.Core.Workspace.SqliteJournal.InMemory = true;
#pragma warning restore CA2255
}
