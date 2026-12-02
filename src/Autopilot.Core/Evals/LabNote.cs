namespace Autopilot.Core.Evals;

/// <summary>
/// The report-only "lab" line of a pull request description: when a change touches prompts or autopilot rules,
/// it says whether an <c>autopilot eval</c> result goes with it. It never blocks anything.
/// </summary>
public static class LabNote
{
    private const int MaxListed = 5;

    /// <summary>Changed paths in a unified diff (the <c>b/</c> side of every <c>diff --git</c> header).</summary>
    public static IReadOnlyList<string> ChangedPaths(string? diff)
    {
        var paths = new List<string>();
        foreach (var raw in (diff ?? string.Empty).Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                continue;
            }

            var at = line.LastIndexOf(" b/", StringComparison.Ordinal);
            if (at >= 0)
            {
                paths.Add(line[(at + 3)..].Trim('"'));
            }
        }

        return paths.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// True for the files that steer the agent: anything in a <c>prompts</c> folder, <c>.claude/</c>,
    /// <c>docs/autonomy.md</c> and the decision records in <c>docs/decisions/</c>.
    /// </summary>
    public static bool IsAgentBehaviour(string path)
    {
        var p = path.Replace('\\', '/').TrimStart('/');
        if (p.StartsWith(".claude/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(p, "docs/autonomy.md", StringComparison.OrdinalIgnoreCase)
            || p.StartsWith("docs/decisions/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var folders = p.Split('/')[..^1];
        return folders.Any(f => string.Equals(f, "prompts", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The line for the description, or null when the change touches no such file.</summary>
    public static string? Line(string? diff)
    {
        var touched = ChangedPaths(diff).Where(IsAgentBehaviour).ToList();
        if (touched.Count == 0)
        {
            return null;
        }

        var listed = string.Join(", ", touched.Take(MaxListed).Select(p => $"`{p}`"))
            + (touched.Count > MaxListed ? $" and {touched.Count - MaxListed} more" : string.Empty);
        return $"Lab: not run. This change touches prompts or rules ({listed}). Measure it with `autopilot eval --runs N` and put the pass rate, turns and tokens here.";
    }
}
