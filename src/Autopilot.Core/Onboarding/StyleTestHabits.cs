using System.Text.RegularExpressions;

namespace Autopilot.Core.Onboarding;

/// <summary>Samples test files and source files and reports test location, test naming, test style, error handling and logging as style facts. Never throws, never writes.</summary>
public static class StyleTestHabits
{
    public const string TestLocationFactName = "test-file-location";
    public const string TestNamingFactName = "test-file-naming";
    public const string TestStyleFactName = "test-style";
    public const string ErrorHandlingFactName = "error-handling";
    public const string LoggingFactName = "logging";

    public const int MaxSampledFiles = 500;
    private const int MaxDepth = 8;
    private const long MaxFileBytes = 256 * 1024;

    private static readonly string[] SkippedDirs = ["bin", "obj", "node_modules", ".git", ".autopilot"];
    private static readonly HashSet<string> TestDirs = new(StringComparer.OrdinalIgnoreCase)
        { "tests", "test", "__tests__", "spec", "specs" };
    private static readonly HashSet<string> CodeExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".cs", ".ts", ".tsx", ".js", ".jsx", ".mjs", ".py", ".go", ".rs", ".java", ".kt" };

    private static readonly (string Label, Regex Rx)[] NamingPatterns =
    [
        ("*Tests.cs", new Regex(@"Tests?\.cs$", RegexOptions.Compiled)),
        ("*.test.ts", new Regex(@"\.test\.(ts|tsx|js|jsx|mjs)$", RegexOptions.Compiled)),
        ("*.spec.ts", new Regex(@"\.spec\.(ts|tsx|js|jsx|mjs)$", RegexOptions.Compiled)),
        ("test_*.py", new Regex(@"^test_.*\.py$", RegexOptions.Compiled)),
        ("*_test.py", new Regex(@"_test\.py$", RegexOptions.Compiled)),
        ("*_test.go", new Regex(@"_test\.go$", RegexOptions.Compiled)),
    ];

    private static readonly Regex DescribeItRx = new(@"\b(describe|it|test)\s*\(\s*['""`]", RegexOptions.Compiled);
    private static readonly Regex AaaRx = new(@"//\s*Arrange|//\s*Act\b|//\s*Assert|#\s*Arrange|#\s*Act\b|#\s*Assert", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly (string Label, Regex Rx)[] ErrorPatterns =
    [
        ("try/catch", new Regex(@"\btry\s*\{|\bcatch\s*[\({]|\btry\s*:|\bexcept\b", RegexOptions.Compiled)),
        ("result-type", new Regex(@"\bResult<|\bOption<|\bEither<|\bResult\[", RegexOptions.Compiled)),
        ("exceptions", new Regex(@"\bthrow\s+new\b|\braise\s+\w|\bthrow\s+\w", RegexOptions.Compiled)),
    ];

    private static readonly (string Label, Regex Rx)[] LoggingPatterns =
    [
        ("ILogger", new Regex(@"\bILogger\b|\bILogger<", RegexOptions.Compiled)),
        ("console.log", new Regex(@"\bconsole\.(log|error|warn|info)\b", RegexOptions.Compiled)),
        ("logging.getLogger", new Regex(@"\blogging\.getLogger\b|\blogging\.(info|warning|error|debug)\b", RegexOptions.Compiled)),
    ];

    public static IReadOnlyList<StyleFact> ReadFacts(string repoRoot)
    {
        var files = new List<string>();
        try { Collect(repoRoot, 0, files); }
        catch (IOException) { /* The files sampled so far are enough; none gives 'unknown' facts. */ }
        catch (UnauthorizedAccessException) { /* Same as above. */ }

        var rel = files.Select(f => Path.GetRelativePath(repoRoot, f).Replace('\\', '/')).ToList();
        var testIdx = new List<int>();
        var srcIdx = new List<int>();
        for (var i = 0; i < rel.Count; i++)
            (IsTestFile(rel[i]) ? testIdx : srcIdx).Add(i);

        if (testIdx.Count == 0) return Unknowns();

        var locVotes = new List<(string Value, string Path)>();
        var nameVotes = new List<(string Value, string Path)>();
        var styleVotes = new List<(string Value, string Path)>();
        foreach (var i in testIdx)
        {
            var p = rel[i];
            var segs = p.Split('/');
            var inTestDir = segs[..^1].Any(s => TestDirs.Contains(s));
            locVotes.Add((inTestDir ? "separate tests folder" : "next to sources", p));

            var name = segs[^1];
            foreach (var (label, rx) in NamingPatterns)
                if (rx.IsMatch(name)) { nameVotes.Add((label, p)); break; }

            var text = TryRead(files[i]);
            if (text is null) continue;
            if (DescribeItRx.IsMatch(text)) styleVotes.Add(("describe/it", p));
            else if (AaaRx.IsMatch(text)) styleVotes.Add(("arrange-act-assert", p));
            else styleVotes.Add(("plain test method names", p));
        }

        var errVotes = new List<(string Value, string Path)>();
        var logVotes = new List<(string Value, string Path)>();
        foreach (var i in srcIdx)
        {
            var text = TryRead(files[i]);
            if (text is null) continue;
            foreach (var (label, rx) in ErrorPatterns)
                if (rx.IsMatch(text)) { errVotes.Add((label, rel[i])); break; }
            foreach (var (label, rx) in LoggingPatterns)
                if (rx.IsMatch(text)) { logVotes.Add((label, rel[i])); break; }
        }

        return
        [
            Dominant(TestLocationFactName, locVotes),
            Dominant(TestNamingFactName, nameVotes),
            Dominant(TestStyleFactName, styleVotes),
            Dominant(ErrorHandlingFactName, errVotes),
            Dominant(LoggingFactName, logVotes),
        ];
    }

    private static IReadOnlyList<StyleFact> Unknowns() =>
    [
        StyleFact.UnknownFact(TestLocationFactName), StyleFact.UnknownFact(TestNamingFactName),
        StyleFact.UnknownFact(TestStyleFactName), StyleFact.UnknownFact(ErrorHandlingFactName),
        StyleFact.UnknownFact(LoggingFactName),
    ];

    private static bool IsTestFile(string relPath)
    {
        var segs = relPath.Split('/');
        var name = segs[^1];
        if (NamingPatterns.Any(n => n.Rx.IsMatch(name))) return true;
        return segs[..^1].Any(s => TestDirs.Contains(s));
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
