using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests.Hidden;

/// <summary>Hidden acceptance test of case c13: the workspace folder is private to its owner (mode 0700) outside Windows.</summary>
public sealed class WorkspacePrivateFolderTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", "private-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    [Fact]
    public void Opening_the_workspace_makes_a_new_folder_private_and_repairs_an_open_one()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(_temp, "ws");
        new Autopilot.Core.Workspace.Workspace(root).Open().Dispose();
        Assert.Equal(OwnerOnly, File.GetUnixFileMode(root));

        File.SetUnixFileMode(root, (UnixFileMode)0b111_101_101);
        new Autopilot.Core.Workspace.Workspace(root).Open().Dispose();
        Assert.Equal(OwnerOnly, File.GetUnixFileMode(root));
    }
}
