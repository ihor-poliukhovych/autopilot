using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Policy;

/// <summary>
/// A run's <c>mcp.json</c> holds the expanded env and the arguments of its MCP servers. The file tools of a run, and a shell command that names
/// the file, are refused the mcp.json of a run: neither in a folder of run folders it may read (<see cref="ToolPolicy.RunConfigFolders"/>) nor in a project folder of the
/// workspace (<see cref="ToolPolicy.WorkspaceProjectsFolder"/>), where the out folders and <c>schedule-runs</c> of every project are. A
/// search returns text of whatever it walks, and a Glob returns names, so a Grep or a Glob of a folder that may hold such a file needs a
/// filter that cannot match it.
/// </summary>
internal static partial class RunConfigGuard
{
    private const string FileName = "mcp.json";

    private const string Rule = "a run's mcp.json can hold credentials and agents cannot read or write it (rule: run-mcp-config)";

    /// <summary>File types of Grep that never include a .json file.</summary>
    private static readonly HashSet<string> SafeTypes = new(StringComparer.Ordinal) { "md", "markdown", "txt", "log" };

    /// <summary>The folders of a project's folder in the workspace that hold the folders of runs.</summary>
    private static readonly HashSet<string> RunFolderNames = new(StringComparer.OrdinalIgnoreCase) { "out", "schedule-runs" };

    /// <summary>The reason to deny the call, or null.</summary>
    public static string? Problem(string tool, JsonElement input, ToolPolicy policy)
    {
        var projectsFolder = policy.WorkspaceProjectsFolder;
        var projects = !string.IsNullOrWhiteSpace(projectsFolder) && Path.IsPathFullyQualified(projectsFolder) ? PolicyPath.Folders(projectsFolder) : null;
        if ((projects is null && policy.RunConfigFolders is not { Count: > 0 }) || input.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var roots = (policy.RunConfigFolders ?? []).Where(f => !string.IsNullOrWhiteSpace(f) && Path.IsPathFullyQualified(f))
            .SelectMany(f => PolicyPath.Folders(f).Select(parts => (Folder: f, Parts: parts))).ToList();
        var trees = PolicyPath.Folders(policy.WorktreeRoot);

        // A path in a project's folder of the workspace, and the number of the part that names the folder below the project; else null.
        // Not in "related" (read-only copies of other repositories), and not in the worktree of a run that itself works inside a
        // project folder: those files are a repository's, not a run's.
        int? InProject(List<string> p)
        {
            foreach (var folder in projects ?? [])
            {
                if (p.Count >= folder.Count + 2
                    && folder.Select((part, i) => PolicyPath.CanBe(p[i], part)).All(x => x)
                    && !PolicyPath.Same(p[folder.Count + 1], "related")
                    && !trees.Any(t => PolicyPath.StartsWith(t, folder) && PolicyPath.StartsWith(p, t)))
                {
                    return folder.Count + 1;
                }
            }

            return null;
        }

        bool IsConfig(string raw) => PolicyPath.Readings(raw, policy.WorktreeRoot).Any(p =>
            p.Count > 0 && PolicyPath.Same(p[^1], FileName) && (InProject(p) is not null || roots.Any(r => PolicyPath.StartsWith(p, r.Parts))));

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
        var readings = PolicyPath.Readings(from, policy.WorktreeRoot);
        var inProject = readings.Select(p => (Parts: p, Below: InProject(p))).Where(x => x.Below is not null).ToList();
        var inside = readings.Any(p => roots.Any(r => PolicyPath.StartsWith(p, r.Parts)))
            || inProject.Any(x => RunFolderNames.Contains(x.Parts[x.Below!.Value]));
        var above = roots.Where(r => readings.Any(p => PolicyPath.StartsWith(r.Parts, p))).ToList();
        if (!inside && inProject.Count == 0 && above.Count == 0)
        {
            return null;
        }

        var pattern = tool == "Glob" ? Text(input, "pattern") : null;
        if (tool == "Glob")
        {
            var name = (pattern ?? string.Empty).Replace('\\', '/').Split('/')[^1];
            if (name.Contains("mcp", StringComparison.OrdinalIgnoreCase) && PolicyPath.CanBe(name, FileName))
            {
                return $"the pattern names a run's MCP config: {Rule}";
            }
        }

        // A single file that is not a config (checked above) holds nothing of one.
        if (File.Exists(Path.GetFullPath(from, policy.WorktreeRoot))
            || (tool == "Glob" ? Excludes(pattern, null) : Excludes(Text(input, "glob"), Text(input, "type"))))
        {
            return null;
        }

        // Inside an out folder or schedule-runs a run can start at any moment; elsewhere only what is there now counts.
        // What follows the projects folder in a reading: the project, then the folders below it.
        var holds = inside || above.Select(r => r.Folder).Distinct(StringComparer.Ordinal).Any(HoldsConfig)
            || inProject.Any(x => HoldsConfig(Path.Combine([projectsFolder!, .. x.Parts.Skip(x.Below!.Value - 1)])));
        if (!holds)
        {
            return null;
        }

        return tool == "Glob"
            ? $"a listing of this folder can name a run's mcp.json; use a pattern such as \"**/*.md\", \"*.log\" or \"**/*.{{md,jsonl}}\", or give a `path` such as \"src\": {Rule}"
            : $"a search of this folder can return the text of a run's mcp.json; add a glob such as \"*.md\", \"*.log\" or \"**/*.{{md,jsonl}}\", or give a `path` such as \"src\": {Rule}";
    }

    private static string? Text(JsonElement input, string field) =>
        input.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } text ? text : null;

    /// <summary>A folder part of plain names, <c>*</c> and <c>**</c>, then a plain file name, <c>*.ext</c> or <c>*.{ext,ext}</c>.</summary>
    [GeneratedRegex(@"^(?:(?:\*\*|\*|[A-Za-z0-9._-]+)/)*(?:(?<name>[A-Za-z0-9._-]+)|\*\.(?<ext>[A-Za-z0-9]+)|\*\.\{(?<ext>[A-Za-z0-9]+)(?:,(?<ext>[A-Za-z0-9]+))*\})\z")]
    private static partial Regex SimpleGlob();

    /// <summary>
    /// True when the filter of a Grep, or the pattern of a Glob, cannot match a file named mcp.json. Only simple shapes of a glob are
    /// known to be safe; every other one counts as able to. A glob, when given, wins over the type.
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
            if (!Directory.Exists(folder))
            {
                return false;
            }

            // Walked entry by entry: links can make a walk endless, so above the cap the folder counts as holding one.
            foreach (var entry in Directory.EnumerateFileSystemEntries(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }))
            {
                if (!PathWalk.Entry() || Path.GetFileName(entry).Equals(FileName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
