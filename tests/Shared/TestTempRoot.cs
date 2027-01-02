namespace Autopilot.TestSupport;

/// <summary>
/// Gives this test host a temp folder of its own, <c>&lt;temp&gt;/autopilot-tests/h-&lt;process id&gt;-&lt;random&gt;</c>, and points
/// the temp variables of the process at it. Everything the tests and their child processes put into the temp folder is
/// then deleted in one step at the end of the run, also what a test forgot; what a killed run left goes when the next
/// host starts (docs/TESTING.md, "Temporary files").
/// </summary>
public static class TestTempRoot
{
    /// <summary>Short on purpose: socket paths end at 107 characters on Linux (about 103 on macOS), many Windows paths at 259.</summary>
    public const string Prefix = "h-";

    private static readonly string[] Variables = OperatingSystem.IsWindows() ? ["TMP", "TEMP"] : ["TMPDIR"];

    private static readonly Lock Sync = new();

    private static readonly Dictionary<string, string?> Before = [];

    private static string? _path;

    private static OwnedHostFolder? _folder;

    private static int _runs;

    /// <summary>The folder of this host, or null when none could be made and the tests use the temp folder of the computer.</summary>
    public static string? Current => _folder?.Path;

    /// <summary>Makes the folder when this host has none. Called before any test code reads the temp path.</summary>
    public static void Use()
    {
        lock (Sync)
        {
            if (_folder is not null) return;

            var temp = Path.GetFullPath(Path.GetTempPath());
            var parent = Path.Combine(temp, "autopilot-tests");

            // A host that runs its tests twice gets the same path again: test classes keep temp paths in static fields.
            _folder = _path is null ? OwnedHostFolder.TryCreate(parent, Prefix) : OwnedHostFolder.TryClaim(_path);
            if (_folder is null) return; // Cleaning up is no reason to fail a run: the tests use the shared temp folder.

            _path = _folder.Path;
            _folder.DeleteAbandoned(Prefix);

            // Folders of hosts built before this class existed: other worktrees can still hold such a build.
            HostFolders.DeleteEnded(parent, "templates-");
            HostFolders.DeleteEnded(temp, "autopilot-tasks-");

            foreach (var name in Variables)
            {
                Before[name] = Environment.GetEnvironmentVariable(name);
                Environment.SetEnvironmentVariable(name, _path);
            }

            ShareNuGetScratch(temp);
        }
    }

    /// <summary>A run or a discovery of this host starts.</summary>
    internal static void Enter()
    {
        lock (Sync)
        {
            _runs++;
            Use();
        }
    }

    /// <summary>The last run of this host has ended: the folder is deleted and the temp variables get their old values.</summary>
    internal static void Leave()
    {
        lock (Sync)
        {
            if (--_runs > 0 || _folder is null) return;

            // A pooled connection keeps its database open, and Windows does not delete an open file.
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var (name, value) in Before) Environment.SetEnvironmentVariable(name, value);

            _folder.Dispose();
            _folder = null;
        }
    }

    /// <summary>
    /// NuGet keeps the locks that protect the package cache of the user in its scratch folder. All processes that use the
    /// cache must see the same locks, so this folder stays where NuGet puts it by default.
    /// </summary>
    private static void ShareNuGetScratch(string temp)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NUGET_SCRATCH")))
        {
            var name = OperatingSystem.IsLinux() ? "NuGetScratch" + Environment.UserName : "NuGetScratch";
            Environment.SetEnvironmentVariable("NUGET_SCRATCH", Path.Combine(temp, name));
        }
    }
}
