namespace Autopilot.Core.Onboarding;

/// <summary>Turns .editorconfig into style facts. Parsing is pure; <see cref="ReadFacts"/> is the thin file reader.</summary>
public static class StyleEditorConfig
{
    public static readonly IReadOnlyList<string> KnownKeys =
    [
        "indent_style", "indent_size", "end_of_line", "charset", "trim_trailing_whitespace", "insert_final_newline",
    ];

    /// <summary>Parses .editorconfig text. A key found in several sections takes the last value; example paths are the globs that set it.</summary>
    public static IReadOnlyList<StyleFact> Parse(string? text)
    {
        var values = new Dictionary<string, string>();
        var globs = new Dictionary<string, List<string>>();
        var section = "";
        var inSection = false;

        foreach (var raw in (text ?? "").Split('\n'))
        {
            var line = raw.Trim().TrimStart('﻿');
            if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;

            if (line[0] == '[')
            {
                var end = line.LastIndexOf(']');
                if (end < 1) continue; // malformed header
                section = line[1..end].Trim();
                inSection = section.Length > 0;
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0) continue; // malformed line
            var key = line[..eq].Trim().ToLowerInvariant();
            var value = line[(eq + 1)..].Trim().ToLowerInvariant();
            if (value.Length == 0 || !KnownKeys.Contains(key)) continue;
            if (!inSection) continue; // preamble keys (root = true) are not style

            values[key] = value;
            if (!globs.TryGetValue(key, out var list)) globs[key] = list = [];
            if (!list.Contains(section)) list.Add(section);
        }

        return KnownKeys
            .Select(k => values.TryGetValue(k, out var v) ? new StyleFact(k, v, 1, globs[k]) : StyleFact.UnknownFact(k))
            .ToArray();
    }

    /// <summary>Reads .editorconfig in the repository root. Missing file gives 'unknown' facts for every known key.</summary>
    public static IReadOnlyList<StyleFact> ReadFacts(string repoRoot)
    {
        var path = Path.Combine(repoRoot, ".editorconfig");
        string? text = null;
        try { if (File.Exists(path)) text = File.ReadAllText(path); }
        catch (IOException) { /* An unreadable .editorconfig gives the same 'unknown' facts as a missing one. */ }
        catch (UnauthorizedAccessException) { /* Same as above. */ }
        return Parse(text);
    }
}
