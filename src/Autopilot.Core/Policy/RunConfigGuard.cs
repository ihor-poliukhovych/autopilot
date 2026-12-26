using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Policy;

/// <summary>
/// A run's <c>mcp.json</c> holds the expanded env and the arguments of its MCP servers. A run that may read a project's out folder
/// (<see cref="ToolPolicy.RunConfigFolders"/>) must not read, search or write the mcp.json of any run there. A search returns text of
/// whatever it walks, so a Grep of a folder that may hold such a file needs a filter that cannot match it.
/// </summary>
internal static partial class RunConfigGuard
{
    private const string FileName = "mcp.json";

    private const string Rule = "a run's mcp.json can hold credentials and agents cannot read or write it (rule: run-mcp-config)";

    /// <summary>File types of Grep that never include a .json file.</summary>
    private static readonly HashSet<string> SafeTypes = new(StringComparer.Ordinal) { "md", "markdown", "txt", "log" };

    /// <summary>The reason to deny the call, or null.</summary>
    public static string? Problem(string tool, JsonElement input, ToolPolicy policy)
    {
        if (policy.RunConfigFolders is not { Count: > 0 } folders || input.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var roots = folders.Where(f => !string.IsNullOrWhiteSpace(f) && Path.IsPathFullyQualified(f))
            .Select(f => (Folder: f, Parts: PolicyPath.Parts(f, string.Empty))).ToList();
        bool IsConfig(string raw)
        {
            var p = PolicyPath.Parts(raw, policy.WorktreeRoot);
            return p.Count > 0 && PolicyPath.Same(p[^1], FileName) && roots.Any(r => PolicyPath.StartsWith(p, r.Parts));
        }

        if (tool == "Bash")
        {
            return Text(input, "command") is { } command && PolicyPath.ShellWords(command).Any(IsConfig) ? $"the command names a run's MCP config: {Rule}" : null;
        }

        foreach (var field in new[] { "file_path", "notebook_path", "path" })
        {
            if (Text(input, field) is { } raw && IsConfig(raw))
            {
                return $"{field} '{raw}': {Rule}";
            }
        }

        if (tool is not ("Grep" or "Glob"))
        {
            return null;
        }

        var from = Text(input, "path") ?? policy.WorktreeRoot;
        var parts = PolicyPath.Parts(from, policy.WorktreeRoot);
        var inside = roots.Any(r => PolicyPath.StartsWith(parts, r.Parts));
        var above = roots.Where(r => PolicyPath.StartsWith(r.Parts, parts)).ToList();
        if (!inside && above.Count == 0)
        {
            return null;
        }

        if (tool == "Glob")
        {
            var name = (Text(input, "pattern") ?? string.Empty).Replace('\\', '/').Split('/')[^1];
            return name.Contains("mcp", StringComparison.OrdinalIgnoreCase) && PolicyPath.CanBe(name, FileName) ? $"the pattern names a run's MCP config: {Rule}" : null;
        }

        // A single file that is not a config (checked above) holds nothing of one.
        if (File.Exists(Path.GetFullPath(from, policy.WorktreeRoot)) || Excludes(Text(input, "glob"), Text(input, "type")))
        {
            return null;
        }

        // Inside the out folder a run can start at any moment; above it (the whole repository) only what is there now counts.
        return inside || above.Any(r => HoldsConfig(r.Folder))
            ? $"a search of this folder can return the text of a run's mcp.json; add a glob such as \"*.md\", \"*.log\" or \"**/*.{{md,jsonl}}\": {Rule}"
            : null;
    }

    private static string? Text(JsonElement input, string field) =>
        input.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } text ? text : null;

    /// <summary>A folder part of plain names, <c>*</c> and <c>**</c>, then a plain file name, <c>*.ext</c> or <c>*.{ext,ext}</c>.</summary>
    [GeneratedRegex(@"^(?:(?:\*\*|\*|[A-Za-z0-9._-]+)/)*(?:(?<name>[A-Za-z0-9._-]+)|\*\.(?<ext>[A-Za-z0-9]+)|\*\.\{(?<ext>[A-Za-z0-9]+)(?:,(?<ext>[A-Za-z0-9]+))*\})\z")]
    private static partial Regex SimpleGlob();

    /// <summary>
    /// True when the filter of a Grep cannot match a file named mcp.json. Only simple shapes of a glob are known to be safe; every
    /// other one counts as able to. A glob, when given, wins over the type.
    /// </summary>
    private static bool Excludes(string? glob, string? type)
    {
        if (glob is null)
        {
            return type is not null && SafeTypes.Contains(type);
        }

        var match = SimpleGlob().Match(glob);
        if (!match.Success)
        {
            return false;
        }

        return match.Groups["name"].Success
            ? !match.Groups["name"].Value.TrimEnd('.').Equals(FileName, StringComparison.OrdinalIgnoreCase)
            : !match.Groups["ext"].Captures.Any(e => e.Value.Equals("json", StringComparison.OrdinalIgnoreCase));
    }

    private static bool HoldsConfig(string folder)
    {
        try
        {
            return Directory.Exists(folder) && Directory.EnumerateFiles(folder, FileName, new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
