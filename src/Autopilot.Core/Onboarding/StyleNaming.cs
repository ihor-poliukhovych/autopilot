using System.Text.RegularExpressions;

namespace Autopilot.Core.Onboarding;

/// <summary>Samples source files and reports file naming, folder naming, identifier casing and import ordering as style facts. Never throws, never writes.</summary>
public static class StyleNaming
{
    public const string FileNamingFactName = "file-naming";
    public const string FolderNamingFactName = "folder-naming";
    public const string IdentifierCasingFactName = "identifier-casing";
    public const string ImportOrderingFactName = "import-ordering";

    public const int MaxSampledFiles = 500;
    private const int MaxDepth = 8;
    private const long MaxFileBytes = 256 * 1024;

    private static readonly string[] SkippedDirs = ["bin", "obj", "node_modules", ".git", ".autopilot"];
    private static readonly HashSet<string> CodeExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".cs", ".ts", ".tsx", ".js", ".jsx", ".mjs", ".py", ".go", ".rs", ".java", ".kt" };

    private static readonly Regex IdentifierRx = new(
        @"\b(?:var|let|const|def|function|fn|func|int|string|bool|double|long)\s+([A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Compiled);

    private static readonly Regex ImportRx = new(
        @"^\s*(?:using\s+(?!var\b|\()(?:static\s+)?([\w.]+)\s*;|import\s+(.+?);?\s*$|from\s+(\S+)\s+import\b)",
        RegexOptions.Compiled);

    /// <summary>Classifies a name (without extension). Returns null when the name is ambiguous (a single lowercase word, digits only).</summary>
    public static string? ClassifyName(string name)
    {
        if (string.IsNullOrEmpty(name) || !char.IsLetter(name[0]) && name[0] != '_') return null;
        var hasUpper = name.Any(char.IsUpper);
        var hasLower = name.Any(char.IsLower);
        if (name.Contains('-') && !hasUpper) return "kebab-case";
        if (name.Contains('_'))
        {
            if (!hasUpper) return "snake_case";
            if (!hasLower) return "SCREAMING_SNAKE_CASE";
            return null;
        }
        if (name.Contains('-')) return null;
        if (char.IsUpper(name[0])) return hasLower ? "PascalCase" : null;
        return hasUpper ? "camelCase" : null;
    }

    public static IReadOnlyList<StyleFact> ReadFacts(string repoRoot)
    {
        var files = new List<string>();
        try { Collect(repoRoot, 0, files); }
        catch (IOException) { /* The files sampled so far are enough; none gives 'unknown' facts. */ }
        catch (UnauthorizedAccessException) { /* Same as above. */ }

        if (files.Count == 0)
            return [StyleFact.UnknownFact(FileNamingFactName), StyleFact.UnknownFact(FolderNamingFactName),
                    StyleFact.UnknownFact(IdentifierCasingFactName), StyleFact.UnknownFact(ImportOrderingFactName)];

        var rel = files.Select(f => Path.GetRelativePath(repoRoot, f).Replace('\\', '/')).ToList();

        var fileVotes = new List<(string Value, string Path)>();
        foreach (var p in rel)
        {
            var name = Path.GetFileName(p);
            var dot = name.IndexOf('.');
            var c = ClassifyName(dot > 0 ? name[..dot] : name);
            if (c is not null) fileVotes.Add((c, p));
        }

        var folderVotes = new List<(string Value, string Path)>();
        var seenDirs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in rel)
        {
            var parts = p.Split('/');
            for (var i = 0; i < parts.Length - 1; i++)
            {
                var dirPath = string.Join('/', parts[..(i + 1)]);
                if (!seenDirs.Add(dirPath)) continue;
                var c = ClassifyName(parts[i]);
                if (c is not null) folderVotes.Add((c, dirPath));
            }
        }

        var identVotes = new List<(string Value, string Path)>();
        var importVotes = new List<(string Value, string Path)>();
        for (var i = 0; i < files.Count; i++)
        {
            var text = TryRead(files[i]);
            if (text is null) continue;
            var lines = text.Split('\n');
            foreach (var line in lines)
            {
                foreach (Match m in IdentifierRx.Matches(line))
                {
                    var c = ClassifyName(m.Groups[1].Value);
                    if (c is "camelCase" or "snake_case" or "PascalCase") identVotes.Add((c, rel[i]));
                }
            }
            var order = ImportOrder(lines);
            if (order is not null) importVotes.Add((order, rel[i]));
        }

        return
        [
            Dominant(FileNamingFactName, fileVotes),
            Dominant(FolderNamingFactName, folderVotes),
            Dominant(IdentifierCasingFactName, identVotes),
            Dominant(ImportOrderingFactName, importVotes),
        ];
    }

    /// <summary>'sorted', 'grouped' (blank-line separated blocks, each sorted) or 'unsorted'. Null when the file has fewer than two imports.</summary>
    public static string? ImportOrder(IEnumerable<string> lines)
    {
        var blocks = new List<List<string>>();
        var current = new List<string>();
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
            {
                if (current.Count > 0) { blocks.Add(current); current = []; }
                continue;
            }
            var m = ImportRx.Match(line);
            if (!m.Success) continue;
            var key = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
            current.Add(key.Trim());
        }
        if (current.Count > 0) blocks.Add(current);

        var all = blocks.SelectMany(b => b).ToList();
        if (all.Count < 2) return null;
        if (IsSorted(all)) return "sorted";
        if (blocks.Count >= 2 && blocks.All(IsSorted)) return "grouped";
        return "unsorted";
    }

    private static bool IsSorted(List<string> items)
    {
        for (var i = 1; i < items.Count; i++)
            if (string.Compare(items[i - 1], items[i], StringComparison.OrdinalIgnoreCase) > 0) return false;
        return true;
    }

    private static StyleFact Dominant(string name, List<(string Value, string Path)> votes)
    {
        if (votes.Count == 0) return StyleFact.UnknownFact(name);
        var top = votes.GroupBy(v => v.Value).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First();
        var examples = top.Select(v => v.Path).Distinct().Take(StyleFact.MaxExamples).ToArray();
        return new StyleFact(name, top.Key, (double)top.Count() / votes.Count, examples);
    }

    private static void Collect(string dir, int depth, List<string> files)
    {
        if (depth > MaxDepth || files.Count >= MaxSampledFiles) return;
        string[] entries;
        try { entries = Directory.GetFileSystemEntries(dir); }
        catch (IOException) { return; }
        catch (UnauthorizedAccessException) { return; }

        Array.Sort(entries, StringComparer.Ordinal);
        foreach (var entry in entries.Where(Directory.Exists))
        {
            if (SkippedDirs.Contains(Path.GetFileName(entry), StringComparer.OrdinalIgnoreCase)) continue;
            Collect(entry, depth + 1, files);
        }
        foreach (var entry in entries.Where(e => !Directory.Exists(e)))
        {
            if (files.Count >= MaxSampledFiles) return;
            if (CodeExtensions.Contains(Path.GetExtension(entry))) files.Add(entry);
        }
    }

    private static string? TryRead(string path)
    {
        try
        {
            return new FileInfo(path).Length > MaxFileBytes ? null : File.ReadAllText(path);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
