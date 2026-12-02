namespace Autopilot.Core.Analysis;

/// <summary>One file or folder of the analyzed folder.</summary>
/// <param name="Path">Relative to the analyzed folder, forward slashes, no trailing slash.</param>
public sealed record IndexEntry(string Path, bool IsDirectory, long Length)
{
    public string Name => Path[(Path.LastIndexOf('/') + 1)..];

    /// <summary>The folder that holds the entry; "." for the top folder.</summary>
    public string Parent => Path.Contains('/', StringComparison.Ordinal) ? Path[..Path.LastIndexOf('/')] : ".";

    public bool NameIs(string name) => Name.Equals(name, StringComparison.OrdinalIgnoreCase);

    public bool HasExtension(string extension) => Name.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// A read-only, bounded listing of a folder: build output, dependency folders and most dot folders are
/// left out, links are not followed, and the walk stops after <see cref="MaxEntries"/> entries.
/// </summary>
public sealed class FolderIndex
{
    public const int MaxEntries = 30_000;
    public const int MaxDepth = 5;

    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "node_modules", "artifacts", "TestResults", "dist", "target", "__pycache__",
        "venv", "env", "site-packages", "coverage", "vendor",
    };

    /// <summary>Dot folders that hold something the analyzer cares about; every other one is skipped.</summary>
    private static readonly HashSet<string> KeptDotFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        ".github", ".claude", ".azuredevops", ".pipelines", ".circleci", ".gitlab", ".devcontainer", ".husky",

        // Rule folders of other coding assistants, listed as context documents.
        ".cursor", ".windsurf", ".clinerules",
    };

    private readonly string? _commit;

    private FolderIndex(string root, List<IndexEntry> entries, bool truncated, string? commit = null)
    {
        Root = root;
        Entries = entries;
        Truncated = truncated;
        _commit = commit;
    }

    public string Root { get; }

    /// <summary>The commit whose files were listed, or null when the folder on disk was listed.</summary>
    public string? Commit => _commit;

    public IReadOnlyList<IndexEntry> Entries { get; }

    /// <summary>True when the walk stopped early because the folder is very large.</summary>
    public bool Truncated { get; }

    public IEnumerable<IndexEntry> Files => Entries.Where(e => !e.IsDirectory);

    public IEnumerable<IndexEntry> Directories => Entries.Where(e => e.IsDirectory);

    public static FolderIndex Build(string root)
    {
        var entries = new List<IndexEntry>();
        var truncated = false;
        var pending = new Queue<(string Folder, int Depth)>();
        pending.Enqueue((root, 0));
        while (pending.Count > 0 && !truncated)
        {
            var (folder, depth) = pending.Dequeue();
            List<FileSystemInfo> children;
            try
            {
                children = [.. new DirectoryInfo(folder).EnumerateFileSystemInfos().OrderBy(c => c.Name, StringComparer.Ordinal)];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var child in children)
            {
                if (entries.Count >= MaxEntries)
                {
                    truncated = true;
                    break;
                }

                if (child.LinkTarget is not null)
                {
                    continue;
                }

                var relative = System.IO.Path.GetRelativePath(root, child.FullName).Replace('\\', '/');
                if (child is DirectoryInfo)
                {
                    var name = child.Name;
                    if (SkippedFolders.Contains(name) || name == ".git" || (name.StartsWith('.') && !KeptDotFolders.Contains(name)))
                    {
                        continue;
                    }

                    entries.Add(new IndexEntry(relative, true, 0));
                    if (depth + 1 < MaxDepth)
                    {
                        pending.Enqueue((child.FullName, depth + 1));
                    }
                }
                else if (child is FileInfo file)
                {
                    entries.Add(new IndexEntry(relative, false, file.Length));
                }
            }
        }

        return new FolderIndex(root, entries, truncated);
    }

    /// <summary>
    /// The files of one commit (<c>git ls-tree</c>), with the same folders left out as <see cref="Build"/>. Files are read
    /// with <c>git show</c>, so what is checked out in the working tree does not matter.
    /// </summary>
    public static FolderIndex FromCommit(string root, string commit, string lsTreeOutput)
    {
        var entries = new List<IndexEntry>();
        var truncated = false;
        foreach (var record in lsTreeOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            // "<mode> <type> <object> <size> TAB <path>"; trees have "-" as size.
            var tab = record.IndexOf('\t', StringComparison.Ordinal);
            if (tab < 0)
            {
                continue;
            }

            var meta = record[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var path = record[(tab + 1)..];
            var segments = path.Split('/');
            if (meta.Length < 4 || meta[1] is not ("blob" or "tree") || segments.Length > MaxDepth)
            {
                continue;
            }

            var isDirectory = meta[1] == "tree";
            var folders = isDirectory ? segments : segments[..^1];
            if (folders.Any(f => SkippedFolders.Contains(f) || f == ".git" || (f.StartsWith('.') && !KeptDotFolders.Contains(f))))
            {
                continue;
            }

            if (entries.Count >= MaxEntries)
            {
                truncated = true;
                break;
            }

            entries.Add(new IndexEntry(path, isDirectory, isDirectory || !long.TryParse(meta[3], out var size) ? 0 : size));
        }

        return new FolderIndex(root, [.. entries.OrderBy(e => e.Path.Count(c => c == '/')).ThenBy(e => e.Path, StringComparer.Ordinal)], truncated, commit);
    }

    /// <summary>The same index seen from <paramref name="folder"/>: paths are relative to it and only its entries stay.</summary>
    public FolderIndex Scope(string folder)
    {
        if (folder == ".")
        {
            return this;
        }

        var prefix = folder.TrimEnd('/') + "/";
        var entries = Entries.Where(e => e.Path.StartsWith(prefix, StringComparison.Ordinal)).Select(e => e with { Path = e.Path[prefix.Length..] }).ToList();
        return new FolderIndex(System.IO.Path.Combine(Root, folder), entries, Truncated, _commit)
        {
            _gitRoot = _gitRoot ?? Root,
            _prefix = _prefix + prefix,
        };
    }

    private string? _gitRoot;
    private string _prefix = string.Empty;

    public bool DirectoryExists(string path) => Entries.Any(e => e.IsDirectory && e.Path.Equals(path, StringComparison.OrdinalIgnoreCase));

    public bool FileExists(string path) => Entries.Any(e => !e.IsDirectory && e.Path.Equals(path, StringComparison.OrdinalIgnoreCase));

    /// <summary>Files directly in <paramref name="folder"/> whose name satisfies <paramref name="match"/>.</summary>
    public IEnumerable<IndexEntry> FilesIn(string folder, Func<IndexEntry, bool> match) =>
        Files.Where(e => e.Parent == folder && match(e));

    /// <summary>The first <paramref name="maxChars"/> characters of a file; empty when it cannot be read.</summary>
    public string Read(string relativePath, int maxChars = 200_000)
    {
        if (_commit is not null)
        {
            return ReadFromCommit(relativePath, maxChars);
        }

        try
        {
            using var reader = new StreamReader(System.IO.Path.Combine(_gitRoot ?? Root, _prefix, relativePath));
            var buffer = new char[maxChars];
            var count = reader.ReadBlock(buffer, 0, maxChars);
            return new string(buffer, 0, count);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private string ReadFromCommit(string relativePath, int maxChars)
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("git")
            {
                WorkingDirectory = _gitRoot ?? Root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            start.ArgumentList.Add("show");
            start.ArgumentList.Add($"{_commit}:{_prefix}{relativePath}");
            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
            using var process = System.Diagnostics.Process.Start(start);
            if (process is null)
            {
                return string.Empty;
            }

            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            var buffer = new char[maxChars];
            var count = process.StandardOutput.ReadBlock(buffer, 0, maxChars);
            process.StandardOutput.ReadToEnd();
            process.WaitForExit(30_000);
            return process.ExitCode == 0 ? new string(buffer, 0, count) : string.Empty;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return string.Empty;
        }
    }
}
