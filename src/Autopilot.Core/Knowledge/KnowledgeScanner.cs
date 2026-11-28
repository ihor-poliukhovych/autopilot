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
