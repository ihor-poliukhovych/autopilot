using System.Globalization;

namespace Autopilot.Core.Knowledge;

/// <summary>Parses and validates the front matter of a knowledge entry. Never throws on bad content.</summary>
public static class FrontMatter
{
    private const string RawSuffix = "\0raw";

    public static KbEntry Parse(string path, string content, string? defaultKind = null)
    {
        var issues = new List<KbIssue>();
        var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        if (lines.Length > 0 && lines[0].Length > 0 && lines[0][0] == '﻿') lines[0] = lines[0][1..];

        Dictionary<string, List<string>>? fields = null;
        var bodyStart = 0;
        if (lines.Length > 0 && lines[0].TrimEnd() == "---")
        {
            var end = -1;
            for (var i = 1; i < lines.Length; i++)
                if (lines[i].TrimEnd() == "---") { end = i; break; }
            if (end > 0)
            {
                fields = ParseFields(lines[1..end]);
                bodyStart = end + 1;
            }
            else issues.Add(new(KbIssueSeverity.Warning, "Front matter is not closed with '---'; ignored."));
        }

        var body = string.Join("\n", lines[bodyStart..]);
        var hasFm = fields is not null;
        fields ??= new(StringComparer.OrdinalIgnoreCase);
        if (!hasFm)
            issues.Add(new(KbIssueSeverity.Warning, "No front matter; defaults applied."));

        string? Scalar(string key) =>
            fields.TryGetValue(key + RawSuffix, out var v) && v[0].Length > 0 ? v[0] : null;

        var title = Scalar("title");
        if (title is null)
        {
            if (hasFm) issues.Add(new(KbIssueSeverity.Error, "Missing title."));
            title = HeadingOf(body) ?? System.IO.Path.GetFileNameWithoutExtension(path);
        }

        var kind = Scalar("kind")?.ToLowerInvariant();
        if (kind is null) kind = defaultKind ?? KbKinds.Note;
        else if (!KbKinds.IsValid(kind))
            issues.Add(new(KbIssueSeverity.Error,
                $"Unknown kind '{kind}'. Allowed: {string.Join(", ", KbKinds.All)}."));

        var updated = Date("updated");
        var reviewed = Date("reviewed");

        var always = false;
        var alwaysRaw = Scalar("always");
        if (alwaysRaw is not null)
        {
            if (bool.TryParse(alwaysRaw, out var b)) always = b;
            else issues.Add(new(KbIssueSeverity.Error, $"Bad value for always: '{alwaysRaw}' (expected true or false)."));
        }

        var sources = List("sources").Select(s => s.TrimStart('#')).Where(s => s.Length > 0).ToList();

        return new KbEntry
        {
            Path = path,
            Title = title,
            Kind = kind,
            Tags = List("tags"),
            Status = Scalar("status"),
            Updated = updated,
            Reviewed = reviewed,
            Sources = sources,
            Always = always,
            Roles = List("roles"),
            Body = body,
            HasFrontMatter = hasFm,
            Issues = issues,
        };

        DateOnly? Date(string key)
        {
            var raw = Scalar(key);
            if (raw is null) return null;
            if (DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                return d;
            issues.Add(new(KbIssueSeverity.Error, $"Bad date for {key}: '{raw}' (expected yyyy-MM-dd)."));
            return null;
        }

        List<string> List(string key) =>
            fields.TryGetValue(key, out var v) ? v.Where(x => x.Length > 0).ToList() : [];
    }

    private static string? HeadingOf(string body)
    {
        foreach (var l in body.Split('\n'))
        {
            var t = l.Trim();
            if (t.StartsWith("# ", StringComparison.Ordinal)) return t[2..].Trim();
        }
        return null;
    }

    // Supports "key: value", "key: [a, b]", "key: a, b" and block lists ("- item").
    private static Dictionary<string, List<string>> ParseFields(string[] lines)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        List<string>? current = null;
        // The whole unsplit value is also stored under key + RawSuffix, so scalars may contain commas.
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.Trim().Length == 0 || line.TrimStart().StartsWith('#')) continue;
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed == "-")
            {
                current?.Add(Unquote(trimmed[1..].Trim()));
                continue;
            }
            var colon = line.IndexOf(':');
            if (colon <= 0 || char.IsWhiteSpace(line[0])) { current = null; continue; }
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            var list = new List<string>();
            map[key] = list;
            current = list;
            if (value.Length == 0) continue;
            map[key + RawSuffix] = [Unquote(value)];
            if (value.StartsWith('[') && value.EndsWith(']')) value = value[1..^1];
            foreach (var part in value.Split(','))
                list.Add(Unquote(part.Trim()));
        }
        return map;
    }

    private static string Unquote(string s) =>
        s.Length >= 2 && (s[0] == '"' && s[^1] == '"' || s[0] == '\'' && s[^1] == '\'') ? s[1..^1] : s;
}
