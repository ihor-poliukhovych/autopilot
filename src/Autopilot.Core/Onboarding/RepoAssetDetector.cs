namespace Autopilot.Core.Onboarding;

/// <summary>Group an agent asset belongs to.</summary>
public enum RepoAssetGroup
{
    RulesAndInstructions,
    SkillsAndCommands,
    McpConfigAndSettings,
}

/// <summary>One detected asset: path relative to the repository root (forward slashes), size in bytes, group.</summary>
public sealed record RepoAsset(string RelativePath, long SizeBytes, RepoAssetGroup Group);

/// <summary>Read-only detection of the repository's own agent assets. Applies and enables nothing.</summary>
public static class RepoAssetDetector
{
    private static readonly HashSet<string> SkippedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj",
    };

    public static IReadOnlyList<RepoAsset> Detect(string root)
    {
        var result = new List<RepoAsset>();
        if (!Directory.Exists(root)) return result;
        Walk(root, root, result);
        return result.OrderBy(a => a.RelativePath, StringComparer.Ordinal).ToList();
    }

    private static void Walk(string root, string dir, List<RepoAsset> result)
    {
        IEnumerable<string> files;
        IEnumerable<string> dirs;
        try
        {
            files = Directory.EnumerateFiles(dir).ToList();
            dirs = Directory.EnumerateDirectories(dir).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var file in files)
        {
            var rel = Relative(root, file);
            var group = Classify(rel);
            if (group is null) continue;
            try
            {
                result.Add(new RepoAsset(rel, new FileInfo(file).Length, group.Value));
            }
            catch (IOException)
            {
                // A file that vanished or cannot be sized is not listed as an asset.
            }
        }

        foreach (var sub in dirs)
        {
            var name = Path.GetFileName(sub);
            if (SkippedDirs.Contains(name)) continue;
            // .claude/worktrees holds whole copies of the repository made by local worktrees: their rule files are not the project's.
            if (name.Equals("worktrees", StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(dir).Equals(".claude", StringComparison.OrdinalIgnoreCase)) continue;
            // A nested linked worktree or submodule has a ".git" file (not a folder) in its root: it is another checkout.
            if (File.Exists(Path.Combine(sub, ".git"))) continue;
            if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
            Walk(root, sub, result);
        }
    }

    private static string Relative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace('\\', '/');

    private static RepoAssetGroup? Classify(string rel)
    {
        var name = rel[(rel.LastIndexOf('/') + 1)..];
        var isRoot = !rel.Contains('/');
        var cmp = StringComparison.OrdinalIgnoreCase;

        if (name.Equals("CLAUDE.md", cmp) || name.Equals("AGENTS.md", cmp)) return RepoAssetGroup.RulesAndInstructions;

        if (rel.StartsWith(".claude/skills/", cmp) || rel.StartsWith(".claude/commands/", cmp) || rel.StartsWith(".claude/agents/", cmp))
            return RepoAssetGroup.SkillsAndCommands;

        if (rel.StartsWith(".claude/", cmp) && rel.Count(c => c == '/') == 1
            && name.StartsWith("settings", cmp) && name.EndsWith(".json", cmp))
            return RepoAssetGroup.McpConfigAndSettings;

        if (isRoot && name.Equals(".mcp.json", cmp)) return RepoAssetGroup.McpConfigAndSettings;

        if (isRoot && (name.Equals(".cursorrules", cmp) || name.Equals(".windsurfrules", cmp) || name.Equals(".clinerules", cmp)))
            return RepoAssetGroup.RulesAndInstructions;
        if (rel.StartsWith(".claude/rules/", cmp) && (name.EndsWith(".md", cmp) || name.EndsWith(".mdc", cmp))) return RepoAssetGroup.RulesAndInstructions;
        if (rel.StartsWith(".cursor/rules/", cmp) || rel.StartsWith(".clinerules/", cmp) || rel.StartsWith(".windsurf/rules/", cmp))
            return RepoAssetGroup.RulesAndInstructions;
        if (rel.Equals(".github/copilot-instructions.md", cmp)) return RepoAssetGroup.RulesAndInstructions;
        if (rel.StartsWith(".github/instructions/", cmp)) return RepoAssetGroup.RulesAndInstructions;

        return null;
    }
}
