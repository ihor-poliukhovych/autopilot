using Autopilot.TestSupport;

namespace Autopilot.Core.Tests;

public sealed class HostFoldersTests : IDisposable
{
    private readonly string _parent = Path.Combine(Path.GetTempPath(), "autopilot-tests", "hostfolders-" + Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        if (Directory.Exists(_parent))
        {
            foreach (var file in Directory.EnumerateFiles(_parent, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_parent, recursive: true);
        }
    }

    private string Folder(string name)
    {
        var path = Path.Combine(_parent, name);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void Only_folders_of_ended_hosts_with_the_prefix_are_deleted_read_only_files_included()
    {
        var ended = Folder("templates-111-aaaaaaaa");
        var readOnly = Path.Combine(ended, "objects", "pack");
        Directory.CreateDirectory(readOnly);
        File.WriteAllText(Path.Combine(readOnly, "x.pack"), "x");
        File.SetAttributes(Path.Combine(readOnly, "x.pack"), FileAttributes.ReadOnly);
        var running = Folder("templates-222-bbbbbbbb");
        var noProcessId = Folder("templates-273e6854a8d1");
        var otherPrefix = Folder("autopilot-tasks-111-cccccccc");

        var deleted = HostFolders.DeleteEnded(_parent, "templates-", processId => processId == 222);

        Assert.Equal(1, deleted);
        Assert.False(Directory.Exists(ended));
        Assert.True(Directory.Exists(running));
        Assert.True(Directory.Exists(noProcessId));
        Assert.True(Directory.Exists(otherPrefix));
    }

    [Fact]
    public void A_new_name_carries_this_process_id_and_a_missing_parent_deletes_nothing()
    {
        Assert.StartsWith($"templates-{Environment.ProcessId}-", HostFolders.NewName("templates-"), StringComparison.Ordinal);
        Assert.Equal(0, HostFolders.DeleteEnded(Path.Combine(_parent, "missing"), "templates-"));
    }
}
