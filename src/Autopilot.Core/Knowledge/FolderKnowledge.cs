using Autopilot.Core.Config;
using Autopilot.Core.Git;

namespace Autopilot.Core.Knowledge;

/// <summary>One row of the knowledge folder tree: a subfolder or a <c>.md</c> file, empty ones included.</summary>
/// <param name="Name">The folder or file name.</param>
/// <param name="Path">The entry path with the <c>folder/</c> prefix and '/' separators.</param>
/// <param name="IsFolder">True for a subfolder.</param>
/// <param name="Empty">A file with no non-whitespace character, or a folder with no <c>.md</c> file at any depth.</param>
/// <param name="Size">The size of a file in bytes; 0 for a folder.</param>
/// <param name="Entry">The parsed entry of a non-empty file; null for a folder and for an empty file.</param>
/// <param name="Children">The rows inside a folder.</param>
public sealed record FolderNode(string Name, string Path, bool IsFolder, bool Empty, long Size, KbEntry? Entry, IReadOnlyList<FolderNode> Children);

/// <summary>What <see cref="FolderKnowledge.Load"/> found. <see cref="Entries"/> holds the non-empty entries only; <see cref="Nodes"/> has every row.</summary>
public sealed record FolderKnowledgeResult(string? Path, bool Exists, IReadOnlyList<KbEntry> Entries, string Hash, string? Warning, IReadOnlyList<FolderNode> Nodes, int Count)
{
    public static FolderKnowledgeResult None { get; } = new(null, false, [], string.Empty, null, [], 0);
}

/// <summary>
/// The knowledge folder a person chose for a project (<c>kb.folder</c>, ADR 0274): read-only context after the project's own
/// knowledge and before the workspace home folder. Only <c>*.md</c> files and subfolders are read, links are skipped, and
/// an empty file is listed on the page but never given to an agent. Loading never throws.
/// </summary>
public static class FolderKnowledge
{
    /// <summary>The path prefix of every entry of the folder.</summary>
    public const string PathPrefix = "folder/";

    public static bool IsSet(string? folder) => !string.IsNullOrWhiteSpace(folder);

    /// <summary>True for a link (symbolic link, junction or reparse point), or a path that cannot be read.</summary>
    public static bool IsLink(string path) => KnowledgeScanner.IsLink(path);

    /// <summary>True for an entry that came from the knowledge folder.</summary>
    public static bool IsFolder(KbEntry entry) => entry.Path.StartsWith(PathPrefix, StringComparison.Ordinal);

    /// <summary>True for a text with no non-whitespace character (this includes an empty text).</summary>
    public static bool IsBlank(string text) => string.IsNullOrWhiteSpace(text.TrimStart('﻿'));

    private static StringComparison PathComparison => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Why a network or device path is refused.</summary>
    public const string NetworkPathMessage = @"The folder must be on this computer: a network path (\\server\share) or a device path (\\?\ or \\.\) is not accepted.";

    /// <summary>
    /// True for a path that starts like a network or device path: two separators (<c>\\server</c>, <c>//server</c>, <c>\\?\</c>,
    /// <c>\\.\</c>) or <c>\??\</c>. It looks at the text only, so it never touches the disk or the network.
    /// </summary>
    public static bool IsNetworkOrDevicePath(string? path)
    {
        var value = path?.Trim() ?? string.Empty;
        return value.Length > 1 && value[0] is '\\' or '/' && (value[1] is '\\' or '/' || (value[1] == '?' && value[0] == '\\'));
    }

    /// <summary>
    /// The problem with a folder value, or null when it is usable (or not set). It must be a full local path, not a drive or
    /// filesystem root, not the repository, the workspace home folder or inside one of them, and it must not contain the
    /// repository, its worktree root, the home folder or the project's data folder. A folder that does not exist is fine.
    /// </summary>
    public static string? Problem(string? folder, string? repositoryRoot = null, string? homeFolder = null, string? dataFolder = null)
    {
        if (!IsSet(folder))
        {
            return null;
        }

        var value = folder!.Trim();
        if (IsNetworkOrDevicePath(value))
        {
            return NetworkPathMessage;
        }

        const string Shape = "The folder must be a full path, for example C:\\Users\\me\\notes or /home/me/notes.";
        if (value.Any(char.IsControl) || !Path.IsPathFullyQualified(value))
        {
            return Shape;
        }

        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Shape;
        }

        // GetFullPath turns a device name such as NUL into a device path.
        if (IsNetworkOrDevicePath(full))
        {
            return NetworkPathMessage;
        }

        var fullRoot = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(fullRoot) || Path.TrimEndingDirectorySeparator(fullRoot).Equals(full, PathComparison) || full.Length <= fullRoot.Length)
        {
            return "The folder must not be a drive or the root of the file system. Choose a folder inside it.";
        }

        if (!string.IsNullOrWhiteSpace(repositoryRoot) && IsInside(full, repositoryRoot))
        {
            return "The folder must not be the project folder or inside it: the repository's own knowledge is already read.";
        }

        var home = string.IsNullOrWhiteSpace(homeFolder) ? HomeKnowledge.Folder : homeFolder;
        if (IsInside(full, home))
        {
            return "The folder must not be the workspace home folder or inside it: that folder is already read.";
        }

        // A folder around one of these would make the read-only guard deny every write and shell command of a run.
        var around = new (string? Path, string Name)[]
        {
            (repositoryRoot, "the project folder"),
            (home, "the workspace home folder"),
            (dataFolder, "Autopilot's data folder of the project"),
            (string.IsNullOrWhiteSpace(repositoryRoot) ? null : GitClient.DefaultWorktreeRoot(repositoryRoot), "the folder of the agents' worktrees"),
        };
        foreach (var (path, name) in around)
        {
            if (!string.IsNullOrWhiteSpace(path) && IsInside(path, full))
            {
                return $"The folder must not contain {name}: agents only read it, so they could not work.";
            }
        }

        return null;
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="root"/> or lies inside it, compared on whole path segments.</summary>
    private static bool IsInside(string path, string root)
    {
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            return full.Equals(r, PathComparison) || full.StartsWith(r + Path.DirectorySeparatorChar, PathComparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// The entries of the folder, with a <c>folder/</c> path prefix. An unset folder gives <see cref="FolderKnowledgeResult.None"/>.
    /// A missing, linked or unreadable folder gives no entries and a warning; it never throws.
    /// </summary>
    public static FolderKnowledgeResult Load(string? folder)
    {
        if (!IsSet(folder))
        {
            return FolderKnowledgeResult.None;
        }

        // A hand-edited config can reach this without validation; the network is not touched.
        if (IsNetworkOrDevicePath(folder))
        {
            return new FolderKnowledgeResult(folder!.Trim(), false, [], string.Empty, $"The knowledge folder {folder.Trim()} was skipped. {NetworkPathMessage}", [], 0);
        }

        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder!.Trim()));
            if (!Directory.Exists(root))
            {
                return new FolderKnowledgeResult(root, false, [], string.Empty, $"The knowledge folder {root} was not found.", [], 0);
            }

            if (KnowledgeScanner.IsLink(root))
            {
                return new FolderKnowledgeResult(root, false, [], string.Empty, $"The knowledge folder {root} is a link and was skipped.", [], 0);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new FolderKnowledgeResult(folder!.Trim(), false, [], string.Empty, $"The knowledge folder {folder.Trim()} could not be read: {ex.Message}.", [], 0);
        }

        try
        {
            var entries = new List<KbEntry>();
            var unreadable = new List<string>();
            var files = 0;
            var nodes = Walk(root, string.Empty, entries, unreadable, ref files);
            var warning = unreadable.Count == 0 ? null : $"The knowledge folder {root} has files that could not be read: {string.Join(", ", unreadable)}.";
            return new FolderKnowledgeResult(root, true, entries, entries.Count == 0 ? string.Empty : HomeKnowledge.Hash(entries), warning, nodes, files);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new FolderKnowledgeResult(root, false, [], string.Empty, $"The knowledge folder {root} could not be read: {ex.Message}.", [], 0);
        }
    }

    // Same walk as KnowledgeScanner.Fill: links skipped, names sorted case-insensitively, folders before files.
    private static List<FolderNode> Walk(string absDir, string rel, List<KbEntry> entries, List<string> unreadable, ref int files)
    {
        var nodes = new List<FolderNode>();
        string[] dirs, mdFiles;
        try
        {
            dirs = Directory.GetDirectories(absDir).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            mdFiles = Directory.GetFiles(absDir, "*.md").Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            unreadable.Add(string.IsNullOrEmpty(rel) ? "(the folder itself)" : rel);
            return nodes;
        }

        foreach (var d in dirs.Where(d => !KnowledgeScanner.IsLink(d)))
        {
            var name = Path.GetFileName(d);
            var childRel = rel.Length == 0 ? name : rel + "/" + name;
            var children = Walk(d, childRel, entries, unreadable, ref files);
            nodes.Add(new FolderNode(name, PathPrefix + childRel, true, !HasFile(children), 0, null, children));
        }

        foreach (var f in mdFiles.Where(f => !KnowledgeScanner.IsLink(f)))
        {
            var name = Path.GetFileName(f);
            var path = PathPrefix + (rel.Length == 0 ? name : rel + "/" + name);
            string text;
            long size;
            try
            {
                text = File.ReadAllText(f);
                size = new FileInfo(f).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unreadable.Add(rel.Length == 0 ? name : rel + "/" + name);
                continue;
            }

            files++;
            if (IsBlank(text))
            {
                nodes.Add(new FolderNode(name, path, false, true, size, null, []));
                continue;
            }

            var entry = FrontMatter.Parse(path, text, KbKinds.Note);
            if (string.IsNullOrWhiteSpace(entry.Kind))
            {
                entry = entry with { Kind = KbKinds.Note };
            }

            entries.Add(entry);
            nodes.Add(new FolderNode(name, path, false, false, size, entry, []));
        }

        return nodes;
    }

    private static bool HasFile(IReadOnlyList<FolderNode> nodes) => nodes.Any(n => !n.IsFolder || HasFile(n.Children));

    /// <summary>
    /// The file of an entry path (<c>folder/...</c>) inside the configured folder, or null. The path has no <c>..</c>, no empty
    /// part, no root and a <c>.md</c> extension, and no part of it up to the file is a link.
    /// </summary>
    public static string? ResolveFile(string? folder, string entryPath, out bool badPath)
    {
        badPath = true;
        var slashed = (entryPath ?? string.Empty).Replace('\\', '/').Trim();
        if (!IsSet(folder) || IsNetworkOrDevicePath(folder) || !slashed.StartsWith(PathPrefix, StringComparison.Ordinal) || Path.IsPathRooted(slashed))
        {
            return null;
        }

        var parts = slashed[PathPrefix.Length..].Split('/');
        if (parts.Any(p => p.Length == 0 || p is "." or ".." || p.Contains(':', StringComparison.Ordinal) || p.Any(char.IsControl))
            || !parts[^1].EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        badPath = false;
        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder!.Trim()));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (!Directory.Exists(root) || KnowledgeScanner.IsLink(root))
        {
            return null;
        }

        var current = root;
        foreach (var part in parts)
        {
            current = Path.Combine(current, part);
            if (!File.Exists(current) && !Directory.Exists(current) || KnowledgeScanner.IsLink(current))
            {
                return null;
            }
        }

        return File.Exists(current) ? current : null;
    }

    /// <summary>
    /// The entries to add after the project's: the folder entries whose override key no project entry has. A folder entry wins over
    /// a home entry, so the caller adds these before the home entries.
    /// </summary>
    public static IEnumerable<KbEntry> Overlay(IReadOnlyList<KbEntry> project, IEnumerable<KbEntry> folderEntries) =>
        HomeKnowledge.Overlay(project, folderEntries);
}
