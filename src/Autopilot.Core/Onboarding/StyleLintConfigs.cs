using System.Text.Json;

namespace Autopilot.Core.Onboarding;

/// <summary>Turns formatter and lint config files (prettier, eslint, stylelint, ruff, black, golangci, dotnet analyzers) into style facts.
/// Each tool has a fixed list of settings. Parsing is pure; <see cref="ReadFacts"/> is the thin file reader.</summary>
public static class StyleLintConfigs
{
    public const string Prettier = "prettier";
    public const string Eslint = "eslint";
    public const string Stylelint = "stylelint";
    public const string Ruff = "ruff";
    public const string Black = "black";
    public const string Golangci = "golangci";
    public const string Dotnet = "dotnet";

    /// <summary>Fixed settings per tool. The fact name is "tool.setting".</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> Settings = new Dictionary<string, IReadOnlyList<string>>
    {
        [Prettier] = ["printWidth", "tabWidth", "semi", "singleQuote", "trailingComma"],
        [Eslint] = ["root", "extends", "parser"],
        [Stylelint] = ["extends", "customSyntax"],
        [Ruff] = ["line-length", "target-version"],
        [Black] = ["line-length", "target-version"],
        [Golangci] = ["run.timeout", "run.go", "linters.default"],
        [Dotnet] = ["dotnet_analyzer_diagnostic.severity", "dotnet_analyzer_diagnostic.category-style.severity", "dotnet_code_quality_unused_parameters"],
    };

    /// <summary>Config files per tool, in priority order (the first file that sets a value wins).</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> Files = new Dictionary<string, IReadOnlyList<string>>
    {
        [Prettier] = [".prettierrc", ".prettierrc.json", ".prettierrc.yml", ".prettierrc.yaml", "package.json"],
        [Eslint] = [".eslintrc", ".eslintrc.json", "package.json"],
        [Stylelint] = [".stylelintrc", ".stylelintrc.json"],
        [Ruff] = ["pyproject.toml", "ruff.toml"],
        [Black] = ["pyproject.toml"],
        [Golangci] = [".golangci.yml", ".golangci.yaml"],
        [Dotnet] = [".editorconfig"],
    };

    public static string FactName(string tool, string setting) => tool + "." + setting;

    /// <summary>Parses the config files of one tool (relative path, text). Absent settings, unknown formats and empty text give 'unknown' facts.</summary>
    public static IReadOnlyList<StyleFact> Parse(string tool, IEnumerable<(string Path, string? Text)> files)
    {
        if (!Settings.TryGetValue(tool, out var settings)) return [];
        var found = new Dictionary<string, (string Value, string Path)>();
        foreach (var (path, text) in files)
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            Dictionary<string, string> flat;
            try { flat = Flatten(tool, path, text.TrimStart('﻿')); }
            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException) { continue; }

            var prefix = PrefixFor(tool, path);
            foreach (var s in settings)
            {
                if (found.ContainsKey(s)) continue;
                var key = tool == Dotnet ? s : prefix + s;
                if (flat.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v)) found[s] = (v.Trim(), path);
            }
        }

        return settings
            .Select(s => found.TryGetValue(s, out var f) ? new StyleFact(FactName(tool, s), f.Value, 1, [f.Path]) : StyleFact.UnknownFact(FactName(tool, s)))
            .ToArray();
    }

    /// <summary>Reads the known config files in the repository root. Never throws, never writes.</summary>
    public static IReadOnlyList<StyleFact> ReadFacts(string repoRoot)
    {
        var facts = new List<StyleFact>();
        foreach (var (tool, names) in Files)
        {
            var files = names.Select(n => (Path: n, Text: TryRead(Path.Combine(repoRoot, n)))).ToList();
            facts.AddRange(Parse(tool, files));
        }
        return facts;
    }

    private static string PrefixFor(string tool, string path)
    {
        var name = System.IO.Path.GetFileName(path).ToLowerInvariant();
        if (name == "package.json") return (tool == Eslint ? "eslintConfig" : tool) + ".";
        if (name == "pyproject.toml") return "tool." + tool + ".";
        return "";
    }

    private static Dictionary<string, string> Flatten(string tool, string path, string text)
    {
        var name = System.IO.Path.GetFileName(path).ToLowerInvariant();
        if (name == ".editorconfig") return FlattenEditorConfig(text);
        if (name.EndsWith(".toml", StringComparison.Ordinal)) return FlattenToml(text);
        if (name.EndsWith(".yml", StringComparison.Ordinal) || name.EndsWith(".yaml", StringComparison.Ordinal)) return FlattenYaml(text);
        if (name.EndsWith(".json", StringComparison.Ordinal)) return FlattenJson(text);
        // Extensionless rc files may be JSON or YAML.
        return text.TrimStart().StartsWith('{') ? FlattenJson(text) : FlattenYaml(text);
    }

    private static Dictionary<string, string> FlattenJson(string text)
    {
        var result = new Dictionary<string, string>();
        var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        using var doc = JsonDocument.Parse(text, options);
        if (doc.RootElement.ValueKind == JsonValueKind.Object) FlattenElement(doc.RootElement, "", result, 0);
        return result;
    }

    private static void FlattenElement(JsonElement obj, string prefix, Dictionary<string, string> result, int depth)
    {
        if (depth > 6) return;
        foreach (var p in obj.EnumerateObject())
        {
            var key = prefix + p.Name;
            switch (p.Value.ValueKind)
            {
                case JsonValueKind.Object: FlattenElement(p.Value, key + ".", result, depth + 1); break;
                case JsonValueKind.String: result[key] = p.Value.GetString() ?? ""; break;
                case JsonValueKind.Number: result[key] = p.Value.GetRawText(); break;
                case JsonValueKind.True: result[key] = "true"; break;
                case JsonValueKind.False: result[key] = "false"; break;
                case JsonValueKind.Array:
                    var items = p.Value.EnumerateArray()
                        .Where(e => e.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                        .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : e.GetRawText());
                    result[key] = string.Join(",", items);
                    break;
            }
        }
    }

    private static string StripComment(string line)
    {
        char quote = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; }
            else if (c is '"' or '\'') quote = c;
            else if (c == '#' && (i == 0 || char.IsWhiteSpace(line[i - 1]))) return line[..i];
        }
        return line;
    }

    private static string Unquote(string v)
    {
        v = v.Trim();
        if (v.Length >= 2 && ((v[0] == '"' && v[^1] == '"') || (v[0] == '\'' && v[^1] == '\''))) return v[1..^1];
        return v;
    }

    private static string FlowList(string v)
    {
        v = v.Trim();
        if (v.StartsWith('[') && v.EndsWith(']'))
            return string.Join(",", v[1..^1].Split(',').Select(Unquote).Where(s => s.Length > 0));
        return Unquote(v);
    }

    private static Dictionary<string, string> FlattenToml(string text)
    {
        var result = new Dictionary<string, string>();
        var section = "";
        foreach (var raw in text.Split('\n'))
        {
            var line = StripComment(raw).Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('['))
            {
                section = line.StartsWith("[[") ? "\0" : line.Trim('[', ']').Trim().Replace("\"", "") + ".";
                continue;
            }
            if (section == "\0") continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = Unquote(line[..eq]);
            var value = line[(eq + 1)..].Trim();
            if (value.StartsWith('{') || value.StartsWith("\"\"\"") || (value.StartsWith('[') && !value.EndsWith(']'))) continue;
            result[section + key] = FlowList(value);
        }
        return result;
    }

    private static Dictionary<string, string> FlattenYaml(string text)
    {
        var result = new Dictionary<string, string>();
        var stack = new List<(int Indent, string Key)>();
        foreach (var raw in text.Split('\n'))
        {
            var noComment = StripComment(raw.TrimEnd('\r'));
            var line = noComment.Trim();
            if (line.Length == 0 || line == "---" || line == "...") continue;
            var indent = noComment.Length - noComment.TrimStart().Length;

            if (line.StartsWith("- ") || line == "-")
            {
                while (stack.Count > 0 && stack[^1].Indent > indent) stack.RemoveAt(stack.Count - 1);
                var item = line.Length > 1 ? line[2..].Trim() : "";
                if (stack.Count == 0 || item.Length == 0 || item.Contains(": ")) continue;
                var parent = string.Join(".", stack.Select(s => s.Key));
                var val = Unquote(item);
                result[parent] = result.TryGetValue(parent, out var existing) && existing.Length > 0 ? existing + "," + val : val;
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon <= 0) throw new ArgumentException("not a yaml mapping line");
            while (stack.Count > 0 && stack[^1].Indent >= indent) stack.RemoveAt(stack.Count - 1);
            var key = Unquote(line[..colon]);
            var value = line[(colon + 1)..].Trim();
            stack.Add((indent, key));
            if (value.Length > 0)
                result[string.Join(".", stack.Select(s => s.Key))] = FlowList(value);
        }
        return result;
    }

    private static Dictionary<string, string> FlattenEditorConfig(string text)
    {
        var result = new Dictionary<string, string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';' or '[') continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var value = line[(eq + 1)..];
            var hash = value.IndexOf(" #", StringComparison.Ordinal);
            if (hash >= 0) value = value[..hash];
            result[line[..eq].Trim().ToLowerInvariant()] = value.Trim().ToLowerInvariant();
        }
        return result;
    }

    private static string? TryRead(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
