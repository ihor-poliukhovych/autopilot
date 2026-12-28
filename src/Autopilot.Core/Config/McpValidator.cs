namespace Autopilot.Core.Config;

/// <summary>Checks of the <c>mcp</c> setting (ADR 0174): names only, no wildcard, the same rules as <c>investigate.mcp</c>.</summary>
internal static class McpValidator
{
    private static readonly System.Text.RegularExpressions.Regex NamePattern = new("^[A-Za-z0-9_.-]+$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static void Check(AutopilotConfig config, List<string> problems)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in config.Mcp ?? [])
        {
            var server = entry?.Server ?? string.Empty;
            if (!NamePattern.IsMatch(server) || server.Contains("__", StringComparison.Ordinal))
            {
                problems.Add($"mcp has the server name \"{server}\". Use a name of the project's .mcp.json with letters, digits, \"-\", \".\" or a single \"_\", and no \"__\".");
                continue;
            }

            if (!seen.Add(server))
            {
                problems.Add($"mcp lists the server \"{server}\" twice. Keep one entry.");
            }

            if (entry!.Icon is not null && IconProblem(entry.Icon) is { } iconProblem)
            {
                problems.Add($"mcp.{server}.icon \"{entry.Icon}\" {iconProblem}");
            }

            Tools(server, entry, problems);
        }
    }

    private static void Tools(string server, McpServerAccess entry, List<string> problems)
    {
        foreach (var (step, tools) in entry.Tools ?? new Dictionary<string, IReadOnlyList<string>>())
        {
            if (!McpServerAccess.Steps.Contains(step, StringComparer.Ordinal))
            {
                problems.Add($"mcp.{server} has the step \"{step}\". Use one of: {string.Join(", ", McpServerAccess.Steps)}.");
                continue;
            }

            foreach (var tool in tools ?? [])
            {
                if (string.IsNullOrWhiteSpace(tool) || !NamePattern.IsMatch(tool) || tool.Contains("__", StringComparison.Ordinal))
                {
                    problems.Add($"mcp.{server}.{step} has the tool \"{tool}\", which is empty, has a wildcard or other characters outside the allowed pattern, or has \"__\". Name each tool exactly, as the server calls it.");
                }
            }
        }
    }

    /// <summary>Why an icon path of the <c>mcp</c> setting is refused (ADR 0283), or null. A path relative to the config folder, inside it, of an image type.</summary>
    public static string? IconProblem(string icon)
    {
        if (string.IsNullOrWhiteSpace(icon))
        {
            return "is empty. Name an image file in the config folder, or remove the icon.";
        }

        if (Path.IsPathRooted(icon) || icon.StartsWith('/') || icon.StartsWith('\\')
            || (icon.Length >= 2 && char.IsAsciiLetter(icon[0]) && icon[1] == ':'))
        {
            return "is absolute. Use a path relative to the project's config folder.";
        }

        var depth = 0;
        foreach (var part in icon.Split('/', '\\'))
        {
            if (part == "..")
            {
                depth--;
            }
            else if (part is not ("." or ""))
            {
                depth++;
            }

            if (depth < 0)
            {
                return "leaves the project's config folder. Keep the file inside it.";
            }
        }

        return McpServerAccess.IconExtensions.Contains(Path.GetExtension(icon), StringComparer.OrdinalIgnoreCase)
            ? null
            : $"is not an image type. Use one of: {string.Join(", ", McpServerAccess.IconExtensions)}.";
    }
}
