namespace Autopilot.TestSupport;

/// <summary>
/// A folder that belongs to one running test host. The host holds an exclusive lock on <c>&lt;folder&gt;.lock</c> as long
/// as it runs. The system frees the lock when the process ends, also when it is killed, so a free lock proves that the
/// host is gone: a process id cannot prove it, because the system gives the number to another process later.
/// </summary>
/// <remarks>
/// The order makes two hosts safe that start and clean at the same moment. The lock comes before the folder and goes
/// after it, so a folder without a held lock is always abandoned. A cleaner that takes the lock of a new host before
/// that host does makes the new host fail to lock, and it takes another name.
/// </remarks>
public sealed class OwnedHostFolder : IDisposable
{
    private const string LockSuffix = ".lock";

    private FileStream? _lock;

    private OwnedHostFolder(string path, FileStream heldLock)
    {
        Path = path;
        _lock = heldLock;
    }

    public string Path { get; }

    /// <summary>A new folder under <paramref name="parent"/>, or null when none can be made or the disk has no file locks.</summary>
    public static OwnedHostFolder? TryCreate(string parent, string prefix)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (TryClaim(System.IO.Path.Combine(parent, HostFolders.NewName(prefix))) is { } owned) return owned;
        }

        return null;
    }

    /// <summary>The folder at <paramref name="path"/>, made when it is missing; null when another holder has its lock.</summary>
    public static OwnedHostFolder? TryClaim(string path)
    {
        FileStream? held = null;
        try
        {
            // A relative temp path would point elsewhere, and the folder would stay, once a test changes the current folder.
            path = System.IO.Path.GetFullPath(path);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            held = TryLock(path + LockSuffix, FileMode.OpenOrCreate);
            if (held is null) return null;

            // Some network disks and a .NET switch turn file locks off. Without a lock nothing would protect the folder.
            using (var second = TryLock(path + LockSuffix, FileMode.Open))
            {
                if (second is not null)
                {
                    Release(held);
                    return null;
                }
            }

            Directory.CreateDirectory(path);
            return new OwnedHostFolder(path, held);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // For example the parent belongs to another user. The caller goes on without a folder of its own.
            if (held is not null) Release(held);
            return null;
        }
    }

    /// <summary>
    /// Deletes the folders next to this one that a host with <paramref name="prefix"/> made and whose host has ended, and
    /// their lock files. Never touches the folder of a running host or a name that no host makes, deletes nothing when the
    /// parent folder is a link, and never throws.
    /// </summary>
    public int DeleteAbandoned(string prefix)
    {
        var deleted = 0;
        var parent = System.IO.Path.GetDirectoryName(Path)!;
        if (HostFolders.IsLink(parent)) return 0;

        foreach (var folder in List(() => Directory.GetDirectories(parent, prefix + "*")))
        {
            if (!HostFolders.IsHostName(System.IO.Path.GetFileName(folder), prefix) || HostFolders.IsLink(folder)) continue;

            using var held = TryLock(folder + LockSuffix, FileMode.OpenOrCreate);
            if (held is null) continue;

            if (Directory.Exists(folder) && HostFolders.TryDelete(folder)) deleted++;
            Release(held);
        }

        // A host killed before it made its folder leaves only the lock file. It is opened, never made: a new one could
        // take the place of the lock that a starting host is about to hold.
        foreach (var file in List(() => Directory.GetFiles(parent, prefix + "*" + LockSuffix)))
        {
            var folder = file[..^LockSuffix.Length];
            if (!HostFolders.IsHostName(System.IO.Path.GetFileName(folder), prefix) || Directory.Exists(folder)) continue;

            using var held = TryLock(file, FileMode.Open);
            if (held is not null) Release(held);
        }

        return deleted;
    }

    /// <summary>Deletes the folder and frees the lock. What cannot be deleted now is left for the next host.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _lock, null) is not { } held) return;

        HostFolders.TryDelete(Path);
        Release(held);
    }

    private static string[] List(Func<string[]> list)
    {
        try
        {
            return list();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return []; // A folder this user may not read holds nothing this host may delete.
        }
    }

    /// <summary>An exclusive lock on the file, or null. <paramref name="opened"/> lets a test act between opening and checking.</summary>
    internal static FileStream? TryLock(string file, FileMode mode, Action? opened = null)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(file, mode, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // Held by its host, or by another host that cleans up at this moment.
        }

        opened?.Invoke();

        // Opening and locking are two steps on Linux: another host may have deleted the file between them, and then this
        // lock is on a file that nobody else can see.
        if (File.Exists(file)) return stream;
        stream.Dispose();
        return null;
    }

    private static void Release(FileStream held)
    {
        try
        {
            // Windows does not delete an open file. Elsewhere the name goes first, so nobody can lock a file about to vanish.
            if (OperatingSystem.IsWindows()) held.Dispose();
            File.Delete(held.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An empty lock file is left; the next host deletes it.
        }
        finally
        {
            held.Dispose();
        }
    }
}
