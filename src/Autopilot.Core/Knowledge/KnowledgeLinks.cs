using System.Text.RegularExpressions;

namespace Autopilot.Core.Knowledge;

/// <summary>Link graph over relative markdown links between entries.</summary>
public sealed partial class KnowledgeLinks
{
    private readonly Dictionary<string, List<string>> _incoming = new(StringComparer.OrdinalIgnoreCase);

    public KnowledgeLinks(IEnumerable<KbEntry> entries)
    {
        var list = entries.ToList();
        var known = new HashSet<string>(list.Select(e => e.Path), StringComparer.OrdinalIgnoreCase);
        foreach (var e in list)
            foreach (var target in Targets(e))
                if (known.Contains(target) && !string.Equals(target, e.Path, StringComparison.OrdinalIgnoreCase))
                {
                    if (!_incoming.TryGetValue(target, out var from)) _incoming[target] = from = [];
                    if (!from.Contains(e.Path, StringComparer.OrdinalIgnoreCase)) from.Add(e.Path);
                }
    }

    /// <summary>Paths of the entries that link to <paramref name="path"/>.</summary>
    public IReadOnlyList<string> LinkedFrom(string path) =>
        _incoming.TryGetValue(path, out var l) ? l.OrderBy(x => x, StringComparer.Ordinal).ToList() : [];

    /// <summary>Project-relative paths of the .md files an entry links to via relative links.</summary>
    public static IEnumerable<string> Targets(KbEntry entry)
    {
        var dir = entry.Path.Contains('/') ? entry.Path[..entry.Path.LastIndexOf('/')] : "";
        foreach (Match m in LinkRegex().Matches(entry.Body))
        {
            var raw = m.Groups[1].Value.Trim('<', '>');
            if (raw.Length == 0 || raw.StartsWith('#') || raw.StartsWith('/') || SchemeRegex().IsMatch(raw)) continue;
            var hash = raw.IndexOfAny(['#', '?']);
            if (hash >= 0) raw = raw[..hash];
            try { raw = Uri.UnescapeDataString(raw); } catch { continue; }
            if (!raw.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) continue;
            var resolved = Resolve(dir, raw);
            if (resolved is not null) yield return resolved;
        }
    }

    private static string? Resolve(string dir, string rel)
    {
        var parts = new List<string>(dir.Length == 0 ? [] : dir.Split('/'));
        foreach (var seg in rel.Replace('\\', '/').Split('/'))
        {
            if (seg is "" or ".") continue;
            if (seg == "..")
            {
                if (parts.Count == 0) return null;
                parts.RemoveAt(parts.Count - 1);
            }
            else parts.Add(seg);
        }
        return string.Join('/', parts);
    }

    [GeneratedRegex(@"\[[^\]]*\]\(\s*([^)\s]+)(?:\s+""[^""]*"")?\s*\)")]
    private static partial Regex LinkRegex();

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9+.\-]*:")]
    private static partial Regex SchemeRegex();
}
