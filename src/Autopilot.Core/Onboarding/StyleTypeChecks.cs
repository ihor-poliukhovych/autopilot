using System.Text.Json;
using System.Xml.Linq;

namespace Autopilot.Core.Onboarding;

/// <summary>Turns tsconfig strictness flags and dotnet Nullable settings into style facts. Parsing is pure; <see cref="ReadFacts"/> is the thin file reader.</summary>
public static class StyleTypeChecks
{
    public const string NullableFactName = "nullable";

    public static readonly IReadOnlyList<string> TsFlags = ["strict", "noImplicitAny", "strictNullChecks", "noUncheckedIndexedAccess"];

    private static readonly string[] NullableValues = ["enable", "disable", "warnings", "annotations"];
    private static readonly string[] SkippedDirs = ["bin", "obj", "node_modules", ".git", ".autopilot"];

    /// <summary>Parses tsconfig.json text (comments and trailing commas allowed). Absent flags, bad or empty text give 'unknown' facts.</summary>
    public static IReadOnlyList<StyleFact> ParseTsconfig(string? text, string path)
    {
        var values = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
                using var doc = JsonDocument.Parse(text.TrimStart('﻿'), options);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("compilerOptions", out var co)
                    && co.ValueKind == JsonValueKind.Object)
                {
                    foreach (var flag in TsFlags)
                    {
                        if (co.TryGetProperty(flag, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            values[flag] = v.ValueKind == JsonValueKind.True ? "true" : "false";
                    }
                }
            }
            catch (JsonException) { /* A tsconfig that is not plain JSON (comments, say) gives no flags. */ }
        }

        return TsFlags
            .Select(f => values.TryGetValue(f, out var v) ? new StyleFact(f, v, 1, [path]) : StyleFact.UnknownFact(f))
            .ToArray();
    }

    /// <summary>Parses csproj / Directory.Build.props files (path, xml text). The most common Nullable value wins; share is its part among files that set it.</summary>
    public static StyleFact ParseNullable(IEnumerable<(string Path, string? Text)> files)
    {
        var found = new List<(string Path, string Value)>();
        foreach (var (path, text) in files)
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            try
            {
                var doc = XDocument.Parse(text.TrimStart('﻿'));
                var value = doc.Descendants()
                    .Where(e => e.Name.LocalName == "Nullable")
                    .Select(e => e.Value.Trim().ToLowerInvariant())
                    .LastOrDefault(v => NullableValues.Contains(v));
                if (value is not null) found.Add((path, value));
            }
            catch (System.Xml.XmlException) { /* A project file that is not valid XML sets no Nullable value. */ }
        }

        if (found.Count == 0) return StyleFact.UnknownFact(NullableFactName);
        var top = found.GroupBy(f => f.Value).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First();
        return new StyleFact(NullableFactName, top.Key, (double)top.Count() / found.Count, top.Select(f => f.Path).ToArray());
    }

    /// <summary>Reads tsconfig.json in the repository root plus csproj and Directory.Build.props files. Never throws, never writes.</summary>
    public static IReadOnlyList<StyleFact> ReadFacts(string repoRoot)
    {
        var facts = new List<StyleFact>();
        facts.AddRange(ParseTsconfig(TryRead(Path.Combine(repoRoot, "tsconfig.json")), "tsconfig.json"));

        var files = new List<(string Path, string? Text)>();
        try
        {
            foreach (var full in Enumerate(repoRoot, 0))
                files.Add((Path.GetRelativePath(repoRoot, full).Replace('\\', '/'), TryRead(full)));
        }
        catch (IOException) { /* The files read so far decide the fact; none gives 'unknown'. */ }
        catch (UnauthorizedAccessException) { /* Same as above. */ }
        facts.Add(ParseNullable(files));
        return facts;
    }

    private static IEnumerable<string> Enumerate(string dir, int depth)
    {
        if (depth > 6) yield break;
        string[] entries;
        try { entries = Directory.GetFileSystemEntries(dir); }
        catch (IOException) { yield break; }
        catch (UnauthorizedAccessException) { yield break; }

        Array.Sort(entries, StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry);
            if (Directory.Exists(entry))
            {
                if (SkippedDirs.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                foreach (var f in Enumerate(entry, depth + 1)) yield return f;
            }
            else if (name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                     || name.Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase))
                yield return entry;
        }
    }

    private static string? TryRead(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
