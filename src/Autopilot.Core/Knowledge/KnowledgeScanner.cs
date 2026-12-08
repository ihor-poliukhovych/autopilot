namespace Autopilot.Core.Knowledge;

/// <summary>
/// Read-only scan of the knowledge folder. Never reads outside the folder, skips symlinks
/// and reparse points, and never throws on bad content.
/// </summary>
public static class KnowledgeScanner
{
    public const string DefaultKbPath = "docs/knowledge";
    public const string AdrPath = "docs/adr";

    public static KbTree Scan(string projectRoot, string? kbPath = null)
    {
        var root = Path.GetFullPath(projectRoot);
        var rel = Normalize(string.IsNullOrWhiteSpace(kbPath) ? DefaultKbPath : kbPath);
        var entries = new List<KbEntry>();
        var kbRoot = ScanFolder(root, rel, null, entries);
        KbNode? adr = null;
        if (!string.Equals(rel, AdrPath, StringComparison.OrdinalIgnoreCase)
            && !rel.StartsWith(AdrPath + "/", StringComparison.OrdinalIgnoreCase)
            && !AdrPath.StartsWith(rel + "/", StringComparison.OrdinalIgnoreCase))
        {
            var node = ScanFolder(root, AdrPath, KbKinds.Adr, entries);
            if (Directory.Exists(Resolve(root, AdrPath) ?? "")) adr = node;
        }

        return new KbTree { Root = kbRoot, AdrRoot = adr, Entries = entries };
    }

    /// <summary>
    /// The knowledge folder of the repository with the workspace store laid over it (ADR 0116): both are scanned, and where both
    /// have an entry at the same path the workspace one wins. The decision records come from the repository only. Without a
    /// <paramref name="workspaceRoot"/> this is <see cref="Scan"/>.
    /// </summary>
    public static KbTree ScanWithWorkspace(string projectRoot, string? workspaceRoot, string? kbPath = null)
    {
        var repo = Scan(projectRoot, kbPath);
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            return repo;
        }

        var overlay = Scan(workspaceRoot, kbPath);
        var wins = overlay.Entries.Where(e => !e.Path.StartsWith(AdrPath + "/", StringComparison.OrdinalIgnoreCase)).ToList();
        var paths = wins.Select(e => e.Path).ToHashSet(StringComparer.Ordinal);
        var entries = repo.Entries.Where(e => !paths.Contains(e.Path)).Concat(wins).ToList();
        return new KbTree { Root = MergeNodes(repo.Root, overlay.Root), AdrRoot = repo.AdrRoot, Entries = entries };
    }

    // Folders of the same path become one folder; an entry of the second tree replaces the entry of the first at its path.
    private static KbNode MergeNodes(KbNode first, KbNode second)
    {
        var merged = new KbNode { Name = first.Name, Path = first.Path, Entry = first.Entry };
        var byPath = new Dictionary<string, KbNode>(StringComparer.Ordinal);
        foreach (var child in first.Children) byPath[child.Path] = child;
        foreach (var child in second.Children)
        {
            byPath[child.Path] = byPath.TryGetValue(child.Path, out var existing) && existing.IsFolder && child.IsFolder
                ? MergeNodes(existing, child)
                : child;
        }

        // Folders before entries, each by name, like a scan.
        merged.Children.AddRange(byPath.Values.OrderBy(n => n.IsFolder ? 0 : 1).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase));
        return merged;
    }

    internal static string Normalize(string path) => path.Replace('\\', '/').Trim().Trim('/');

    /// <summary>Resolves a relative path under root; null when it escapes root or is absolute.</summary>
    internal static string? Resolve(string root, string relative)
    {
        if (Path.IsPathRooted(relative)) return null;
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    internal static bool IsLink(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return true; }
    }

    private static KbNode ScanFolder(string projectRoot, string relFolder, string? forcedKind, List<KbEntry> entries)
    {
        var node = new KbNode { Name = relFolder.Split('/').Last(), Path = relFolder };
        var abs = Resolve(projectRoot, relFolder);
        if (abs is not null && Directory.Exists(abs) && !HasLinkInChain(projectRoot, abs))
            Fill(projectRoot, abs, node, forcedKind, entries);
        return node;
    }

    // A symlinked folder anywhere between the project root and the knowledge folder would
    // let the scan leave the project, so refuse the whole folder.
    private static bool HasLinkInChain(string projectRoot, string abs)
    {
        var stop = projectRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var dir = new DirectoryInfo(abs); dir is not null && !string.Equals(dir.FullName.TrimEnd(Path.DirectorySeparatorChar), stop, StringComparison.OrdinalIgnoreCase); dir = dir.Parent)
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return true;
        return false;
    }

    private static void Fill(string projectRoot, string absDir, KbNode node, string? forcedKind, List<KbEntry> entries)
    {
        string[] dirs, files;
        try
        {
            dirs = Directory.GetDirectories(absDir).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            files = Directory.GetFiles(absDir, "*.md").Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch { return; }

        foreach (var d in dirs.Where(d => !IsLink(d)))
        {
            var child = new KbNode { Name = Path.GetFileName(d), Path = RelPath(projectRoot, d) };
            Fill(projectRoot, d, child, forcedKind, entries);
            node.Children.Add(child);
        }

        foreach (var f in files.Where(f => !IsLink(f)))
        {
            string content;
            try { content = File.ReadAllText(f); }
            catch { continue; }
            var path = RelPath(projectRoot, f);
            var entry = FrontMatter.Parse(path, content, forcedKind);
            if (forcedKind is not null) entry = entry with { Kind = forcedKind };
            entries.Add(entry);
            node.Children.Add(new KbNode { Name = Path.GetFileName(f), Path = path, Entry = entry });
        }
    }

    private static string RelPath(string root, string abs) => Path.GetRelativePath(root, abs).Replace('\\', '/');
}
