using System.Collections.Concurrent;
using Autopilot.Core.Process;
using Autopilot.TestSupport;

namespace Autopilot.Core.Tests;

public sealed class TestTempRootTests : IDisposable
{
    private const string Prefix = TestTempRoot.Prefix;

    private readonly string _parent = Path.Combine(Path.GetTempPath(), "autopilot-tests", "roots-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose() => HostFolders.TryDelete(_parent);

    private OwnedHostFolder Create() => OwnedHostFolder.TryCreate(_parent, Prefix) ?? throw new InvalidOperationException("no folder");

    /// <summary>What a killed host leaves: its folder with files, and a lock file that nobody holds.</summary>
    private string Abandoned(string name, bool withLockFile = true)
    {
        var folder = Path.Combine(_parent, name);
        Directory.CreateDirectory(Path.Combine(folder, "repo"));
        File.WriteAllText(Path.Combine(folder, "repo", "a.txt"), "a");
        File.SetAttributes(Path.Combine(folder, "repo", "a.txt"), FileAttributes.ReadOnly);
        if (withLockFile) File.WriteAllText(folder + ".lock", string.Empty);
        return folder;
    }

    [Fact]
    public void The_temp_path_of_this_host_is_its_own_folder()
    {
        var root = TestTempRoot.Current;

        Assert.NotNull(root);
        Assert.Equal(root, Path.TrimEndingDirectorySeparator(Path.GetTempPath()));
        Assert.StartsWith($"{Prefix}{Environment.ProcessId}-", Path.GetFileName(root), StringComparison.Ordinal);
        Assert.Equal("autopilot-tests", Path.GetFileName(Path.GetDirectoryName(root)));
    }

    [Fact]
    public async Task A_child_process_gets_the_temp_folder_of_the_host()
    {
        var result = OperatingSystem.IsWindows()
            ? await ProcessRunner.RunAsync("cmd", ["/c", "echo %TEMP%"], Path.GetTempPath())
            : await ProcessRunner.RunAsync("sh", ["-c", "echo \"$TMPDIR\""], Path.GetTempPath());

        Assert.Equal(TestTempRoot.Current, result.StandardOutput.Trim());
    }

    [Fact]
    public void A_host_deletes_its_folder_and_its_lock_file_when_it_ends()
    {
        var owned = Create();
        File.WriteAllText(Path.Combine(owned.Path, "left-by-a-test.txt"), "x");

        owned.Dispose();

        Assert.Empty(Directory.GetFileSystemEntries(_parent));
    }

    [Fact]
    public void The_next_host_deletes_the_folders_of_stopped_hosts()
    {
        Abandoned(Prefix + "111-aaaaaaaa");
        Abandoned(Prefix + "222-bbbbbbbb", withLockFile: false);
        File.WriteAllText(Path.Combine(_parent, Prefix + "333-cccccccc.lock"), string.Empty);
        using var owned = Create();

        Assert.Equal(2, owned.DeleteAbandoned(Prefix));

        Assert.Equal([owned.Path], Directory.GetDirectories(_parent));
        Assert.Equal([owned.Path + ".lock"], Directory.GetFiles(_parent));
    }

    [Fact]
    public void The_folder_of_a_stopped_host_goes_even_when_its_process_id_is_in_use_again()
    {
        var folder = Abandoned($"{Prefix}{Environment.ProcessId}-aaaaaaaa");
        using var owned = Create();

        Assert.Equal(1, owned.DeleteAbandoned(Prefix));

        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void The_folder_of_a_running_host_and_a_folder_with_another_name_stay()
    {
        using var running = Create();
        var oldFormat = Abandoned("273e6854a8d1");
        using var owned = Create();

        Assert.Equal(0, owned.DeleteAbandoned(Prefix));

        Assert.True(Directory.Exists(running.Path));
        Assert.True(Directory.Exists(oldFormat));
        Assert.Null(OwnedHostFolder.TryClaim(running.Path));
    }

    [Theory]
    [InlineData("h-notes")]
    [InlineData("h-111-notes")]
    [InlineData("h-111-aaaaaaaab")]
    [InlineData("h-111-AAAAAAAA")]
    [InlineData("h-x-aaaaaaaa")]
    public void A_folder_or_lock_file_that_no_host_can_have_made_stays(string name)
    {
        var folder = Abandoned(name, withLockFile: false);
        var lockFile = Path.Combine(_parent, name + "0.lock");
        File.WriteAllText(lockFile, "x");
        using var owned = Create();

        Assert.Equal(0, owned.DeleteAbandoned(Prefix));
        Assert.Equal(0, HostFolders.DeleteEnded(_parent, Prefix, processId => processId == Environment.ProcessId));

        Assert.True(Directory.Exists(folder));
        Assert.True(File.Exists(lockFile));
    }

    [Fact]
    public void Nothing_is_deleted_when_the_parent_folder_is_a_link()
    {
        if (OperatingSystem.IsWindows()) return; // See the link test below.

        var folder = Abandoned(Prefix + "111-aaaaaaaa");
        var link = _parent + "-link";
        Directory.CreateSymbolicLink(link, _parent);
        try
        {
            using var owned = OwnedHostFolder.TryCreate(link, Prefix);

            Assert.NotNull(owned);
            Assert.Equal(0, owned.DeleteAbandoned(Prefix));
            Assert.Equal(0, HostFolders.DeleteEnded(link, Prefix, processId => processId != 111));
            Assert.Equal(0, HostFolders.DeleteEnded(link + "/", Prefix, processId => processId != 111));
            Assert.True(Directory.Exists(folder));
            Assert.True(File.Exists(folder + ".lock"));
        }
        finally
        {
            File.Delete(link);
        }
    }

    [Fact]
    public void A_folder_under_a_relative_parent_has_an_absolute_path()
    {
        using var owned = OwnedHostFolder.TryCreate(Path.GetRelativePath(Environment.CurrentDirectory, _parent), Prefix);

        Assert.NotNull(owned);
        Assert.True(Path.IsPathFullyQualified(owned.Path));
    }

    [Fact]
    public void A_lock_on_a_file_that_another_host_deleted_in_between_does_not_count()
    {
        if (OperatingSystem.IsWindows()) return; // An open file cannot be deleted there, so this cannot happen.

        Directory.CreateDirectory(_parent);
        var file = Path.Combine(_parent, "x.lock");

        using var held = OwnedHostFolder.TryLock(file, FileMode.OpenOrCreate, opened: () => File.Delete(file));

        Assert.Null(held);
    }

    [Fact]
    public async Task A_finished_test_run_leaves_nothing_in_the_temp_folder()
    {
        var (result, temp) = await RunOneTestInAnotherHostAsync();

        // The test that ran there passes only when that host had a folder of its own.
        Assert.True(result.Succeeded, result.Output);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(temp, "autopilot-tests")));
    }

    [Fact]
    public async Task A_host_without_working_file_locks_takes_no_folder_of_its_own()
    {
        if (OperatingSystem.IsWindows()) return; // .NET can switch file locks off only on Unix.

        var (result, _) = await RunOneTestInAnotherHostAsync(("DOTNET_SYSTEM_IO_DISABLEFILELOCKING", "1"));

        Assert.False(result.Succeeded, result.Output);
        Assert.Contains("Assert.NotNull() Failure", result.Output, StringComparison.Ordinal);
    }

    /// <summary>Runs <see cref="The_temp_path_of_this_host_is_its_own_folder"/> in a new test host with an empty temp folder.</summary>
    private async Task<(ProcessResult Result, string Temp)> RunOneTestInAnotherHostAsync(params (string Name, string Value)[] variables)
    {
        var temp = Path.Combine(_parent, "t");
        Directory.CreateDirectory(temp);
        var environment = new Dictionary<string, string?> { ["TMPDIR"] = temp, ["TMP"] = temp, ["TEMP"] = temp, ["AUTOPILOT_WORKSPACE"] = null };
        foreach (var (name, value) in variables) environment[name] = value;

        var test = $"{typeof(TestTempRootTests).FullName}.{nameof(The_temp_path_of_this_host_is_its_own_folder)}";
        var result = await ProcessRunner.RunAsync(
            "dotnet", ["vstest", typeof(TestTempRootTests).Assembly.Location, $"--TestCaseFilter:FullyQualifiedName={test}"], _parent, environment: environment);
        return (result, temp);
    }

    [Fact]
    public async Task Hosts_that_start_and_clean_at_the_same_moment_never_delete_each_other()
    {
        for (var i = 0; i < 20; i++) Abandoned($"{Prefix}{i}-aaaaaaaa");
        var problems = new ConcurrentQueue<string>();

        void StartCleanAndEnd()
        {
            for (var i = 0; i < 50; i++)
            {
                using var owned = Create();
                var file = Path.Combine(owned.Path, "mine.txt");
                File.WriteAllText(file, "x");
                owned.DeleteAbandoned(Prefix);
                if (!File.Exists(file)) problems.Enqueue(owned.Path);
            }
        }

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(StartCleanAndEnd)));

        Assert.Empty(problems);
        using var last = Create();
        last.DeleteAbandoned(Prefix);
        Assert.Equal([last.Path], Directory.GetDirectories(_parent));
    }

    [Fact]
    public void Deleting_a_folder_that_is_already_gone_succeeds() =>
        Assert.True(HostFolders.TryDelete(Path.Combine(_parent, "missing")));

    [Fact]
    public void Deleting_a_folder_removes_a_link_and_keeps_what_is_behind_it()
    {
        if (OperatingSystem.IsWindows()) return; // Making a symbolic link there needs a right that a normal user does not have.

        var outside = Path.Combine(_parent, "outside");
        Directory.CreateDirectory(outside);
        var kept = Path.Combine(outside, "kept.txt");
        File.WriteAllText(kept, "x");
        File.SetAttributes(kept, FileAttributes.ReadOnly);
        var folder = Abandoned(Prefix + "111-aaaaaaaa");
        Directory.CreateSymbolicLink(Path.Combine(folder, "link"), outside);
        File.CreateSymbolicLink(Path.Combine(folder, "file-link"), kept);

        // A folder that its owner may not write makes the first try fail, so both ways of deleting meet the links.
        File.SetUnixFileMode(Path.Combine(folder, "repo"), UnixFileMode.UserRead | UnixFileMode.UserExecute);

        Assert.True(HostFolders.TryDelete(folder));

        Assert.False(Directory.Exists(folder));
        Assert.True(File.Exists(kept));
        Assert.True(File.GetAttributes(kept).HasFlag(FileAttributes.ReadOnly));
    }

    [Fact]
    public void Opening_the_permissions_of_a_folder_changes_nothing_behind_a_link_in_it()
    {
        if (OperatingSystem.IsWindows()) return; // See above.

        const UnixFileMode readOnly = UnixFileMode.UserRead | UnixFileMode.UserExecute;
        var outside = Path.Combine(_parent, "outside");
        Directory.CreateDirectory(outside);
        File.SetUnixFileMode(outside, readOnly);
        var folder = Abandoned(Prefix + "111-aaaaaaaa");

        // The link is in the folder that refuses to go, so the first try cannot delete it and the second one meets it.
        var repo = Path.Combine(folder, "repo");
        Directory.CreateSymbolicLink(Path.Combine(repo, "link"), outside);
        File.SetUnixFileMode(repo, readOnly);

        Assert.True(HostFolders.TryDelete(folder));

        Assert.Equal(readOnly, File.GetUnixFileMode(outside));
    }

    [Fact]
    public void A_link_with_the_name_of_a_stopped_host_is_left_alone()
    {
        if (OperatingSystem.IsWindows()) return; // See above.

        var outside = Path.Combine(_parent, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "kept.txt"), "x");
        Directory.CreateSymbolicLink(Path.Combine(_parent, Prefix + "111-aaaaaaaa"), outside);
        using var owned = Create();

        Assert.Equal(0, owned.DeleteAbandoned(Prefix));
        Assert.Equal(0, HostFolders.DeleteEnded(_parent, Prefix, processId => processId != 111));

        Assert.True(File.Exists(Path.Combine(outside, "kept.txt")));
    }
}
