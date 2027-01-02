namespace Autopilot.Web.Tests;

/// <summary>ADR 0346: the tests of the site start hundreds of hosts in one process. None of them may take one of the few inotify instances of the computer.</summary>
public sealed class FileWatcherTests
{
    private const int Hosts = 200;

    private static int InotifyInstances() =>
        Directory.EnumerateFileSystemEntries("/proc/self/fd").Count(fd =>
        {
            try
            {
                return new FileInfo(fd).LinkTarget?.Contains("inotify", StringComparison.Ordinal) == true;
            }
            catch (IOException)
            {
                // Closed by another test between the listing and the read.
                return false;
            }
        });

    [Fact]
    public async Task Many_test_hosts_start_no_file_watcher()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // Only Linux has this limit and shows the instances of a process.
        }

        var hosts = new List<UiFixture>();
        try
        {
            for (var i = 0; i < Hosts; i++)
            {
                hosts.Add(new UiFixture());
            }

            Assert.Equal(0, InotifyInstances());
        }
        finally
        {
            foreach (var host in hosts)
            {
                await host.DisposeAsync();
            }
        }
    }
}
