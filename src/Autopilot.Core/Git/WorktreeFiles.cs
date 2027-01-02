using System.IO.Enumeration;
using System.Security.Cryptography;

namespace Autopilot.Core.Git;

/// <summary>
/// File operations inside one worktree, by the paths git prints. None of them goes through a link: a link is an entry of its
/// own, and what it points to is never read, written or deleted.
/// </summary>
internal sealed class WorktreeFiles(string worktree)
{
    /// <summary>The <see cref="Look"/> of a path with nothing there.</summary>
    public const string Absent = "absent";

    /// <summary>The <see cref="Look"/> of a folder.</summary>
    public const string Folder = "folder";

    private static readonly EnumerationOptions WithoutLinks = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };

    private readonly string _root = Path.GetFullPath(worktree);

    /// <summary>The full path. git ends the name of an untracked repository with a '/'.</summary>
    public string Full(string path) => Path.Combine(_root, path.TrimEnd('/').Replace('/', Path.DirectorySeparatorChar));

    /// <summary>What is at the path now, as a text to compare: nothing, a folder, a link with its target, or a file with its size, time and mode.</summary>
    public string Look(string path)
    {
        var info = new FileInfo(Full(path));
        return InTheWay(path) ? Absent
            : info.LinkTarget is { } target ? "link " + target
            : Directory.Exists(info.FullName) ? Folder
            : !info.Exists ? Absent
            : $"file {info.Length} {info.LastWriteTimeUtc.Ticks} {(OperatingSystem.IsWindows() ? 0 : (int)info.UnixFileMode)}";
    }

    /// <summary>True when a folder above the path is now a link or a file, so the path leads somewhere else or nowhere.</summary>
    public bool InTheWay(string path)
    {
        for (var parent = Path.GetDirectoryName(Full(path)); parent is not null && parent.Length > _root.Length; parent = Path.GetDirectoryName(parent))
        {
            var info = new FileInfo(parent);
            if (info.LinkTarget is not null || info.Exists)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True for a folder (not a link to one) with something in it.</summary>
    public bool HoldsFiles(string path) => Look(path) == Folder && Directory.EnumerateFileSystemEntries(Full(path)).Any();

    /// <summary>True when the path is a file with the content and the mode of <paramref name="copy"/>.</summary>
    public bool IsSameFile(string path, string copy)
    {
        try
        {
            var file = new FileInfo(Full(path));
            if (!Look(path).StartsWith("file ", StringComparison.Ordinal) || file.Length != new FileInfo(copy).Length
                || (!OperatingSystem.IsWindows() && file.UnixFileMode != File.GetUnixFileMode(copy)))
            {
                return false;
            }

            using var left = file.OpenRead();
            using var right = File.OpenRead(copy);
            return SHA256.HashData(left).AsSpan().SequenceEqual(SHA256.HashData(right));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not readable now: not known to be the same.
            return false;
        }
    }

    /// <summary>Deletes the file, link or folder at the path and the folders above it that are empty then.</summary>
    public void Delete(string path)
    {
        var full = Full(path);
        var info = new FileInfo(full);
        var isLink = info.LinkTarget is not null;
        if (Directory.Exists(full) && !isLink)
        {
            DeleteDirectory(full);
        }
        else if (Directory.Exists(full) && OperatingSystem.IsWindows())
        {
            // Windows deletes a link to a folder as a folder.
            Directory.Delete(full);
        }
        else if (isLink || info.Exists)
        {
            if (!isLink && info.IsReadOnly)
            {
                File.SetAttributes(full, FileAttributes.Normal);
            }

            File.Delete(full);
        }

        DeleteEmptyParents(full);
    }

    /// <summary>Moves a file or link to a path where nothing is, and deletes the folders that are empty then. It never overwrites.</summary>
    public void Move(string from, string to)
    {
        var target = Full(to);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Move(Full(from), target, overwrite: false);
        DeleteEmptyParents(Full(from));
    }

    /// <summary>The files and links below a folder, install folders left out. Nothing when the folder is gone or a link now.</summary>
    public IEnumerable<string> FilesBelow(string folder)
    {
        if (Look(folder) != Folder)
        {
            return [];
        }

        var full = Full(folder);
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.None, IgnoreInaccessible = true };
        return new FileSystemEnumerable<string>(full, (ref FileSystemEntry e) => folder + Path.GetRelativePath(full, e.ToFullPath()).Replace(Path.DirectorySeparatorChar, '/'), options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory || IsLink(ref e),
            ShouldRecursePredicate = (ref FileSystemEntry e) => !IsLink(ref e) && e.FileName is not ("node_modules" or ".venv"),
        };

        static bool IsLink(ref FileSystemEntry e) => (e.Attributes & FileAttributes.ReparsePoint) != 0;
    }

    private void DeleteEmptyParents(string full)
    {
        try
        {
            for (var parent = Path.GetDirectoryName(full); parent is not null && parent.Length > _root.Length && !Directory.EnumerateFileSystemEntries(parent).Any(); parent = Path.GetDirectoryName(parent))
            {
                Directory.Delete(parent);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // git does not see an empty folder, so one that stays changes nothing.
        }
    }

    /// <summary>Makes the path a copy of the file <paramref name="copy"/>, or a link to <paramref name="linkTarget"/>. Nothing may be there.</summary>
    public void Create(string path, string? copy, string? linkTarget)
    {
        var full = Full(path);
        var parent = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(parent);
        if (linkTarget is null)
        {
            // Takes the mode along, the executable bit included.
            File.Copy(copy!, full);
        }
        else if (Directory.Exists(Path.GetFullPath(linkTarget, parent)))
        {
            // Windows tells a link to a folder from a link to a file.
            Directory.CreateSymbolicLink(full, linkTarget);
        }
        else
        {
            File.CreateSymbolicLink(full, linkTarget);
        }
    }

    /// <summary>Deletes a folder with its read-only files. A folder that is already gone is fine.</summary>
    public static void DeleteDirectory(string path)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", WithoutLinks))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(path, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
            // Already gone: the folder is deleted, which is what was asked for.
        }
    }
}
