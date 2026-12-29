namespace Autopilot.Core.Config;

/// <summary>Checks of the trust level, the repository agent files and the knowledge base.</summary>
internal static class KnowledgeValidator
{
    public static void Check(AutopilotConfig config, List<string> problems)
    {
        if (!TrustLevels.All.Contains(config.Trust ?? string.Empty, StringComparer.Ordinal))
        {
            problems.Add($"trust is \"{config.Trust}\". Use one of: {string.Join(", ", TrustLevels.All)}.");
        }

        RepoAssetSettings(config, problems);

        if (!KbStorage.All.Contains(config.Kb?.Storage ?? string.Empty, StringComparer.Ordinal))
        {
            problems.Add($"kb.storage is \"{config.Kb?.Storage}\". Use one of: {string.Join(", ", KbStorage.All)}.");
        }

        if (Autopilot.Core.Knowledge.FolderKnowledge.Problem(config.Kb?.Folder) is { } folderProblem)
        {
            problems.Add($"kb.folder: {folderProblem}");
        }
    }

    private static void RepoAssetSettings(AutopilotConfig config, List<string> problems)
    {
        if (!RepoAssets.All.Contains(config.RepoAssets ?? string.Empty, StringComparer.Ordinal))
        {
            problems.Add($"repoAssets is \"{config.RepoAssets}\". Use one of: {string.Join(", ", RepoAssets.All)}.");
        }

        if ((config.RepoAssetFiles?.Count ?? 0) > RepoAssets.MaxFiles)
        {
            problems.Add($"repoAssetFiles lists {config.RepoAssetFiles!.Count} files. Select at most {RepoAssets.MaxFiles}.");
        }

        foreach (var file in config.RepoAssetFiles ?? [])
        {
            if (!RepoAssets.IsValidFilePath(file))
            {
                problems.Add($"repoAssetFiles has \"{file}\". Use a path inside the repository, such as \".claude/rules/code-style.md\".");
            }
        }
    }
}
