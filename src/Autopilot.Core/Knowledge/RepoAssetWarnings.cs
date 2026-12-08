using Autopilot.Core.Config;
using Autopilot.Core.Onboarding;

namespace Autopilot.Core.Knowledge;

/// <summary>A repository agent file that asks the agent to wait for a person, and the phrase that says so.</summary>
public sealed record WaitForPersonWarning(string Path, string Phrase);

/// <summary>
/// Finds repository agent files, among those an agent run will get, that ask to wait for a person. A run is unattended,
/// so nobody answers and the run stalls or ends early. This is a warning for doctor and the settings page, never a block.
/// The check is a plain phrase search, so it can miss wording and can fire on a file that only quotes a phrase.
/// </summary>
public static class RepoAssetWarnings
{
    public static IReadOnlyList<string> Phrases { get; } =
    [
        "wait for approval", "wait for my approval", "wait for confirmation", "wait for the user", "wait for user",
        "wait for my confirmation", "wait for a human", "wait for human", "ask the user", "ask the human",
        "ask for confirmation", "ask for approval", "ask before proceeding", "get approval before", "confirm with the user",
        "await approval", "await confirmation", "until the user approves", "until i approve", "until approved",
    ];

    public static IReadOnlyList<WaitForPersonWarning> Find(string root, string repoAssets, IReadOnlyList<string>? selectedFiles)
    {
        var sources = RepoAssets.AllowedSources(repoAssets);
        var selected = (selectedFiles ?? []).Select(RepoAssets.NormalizeFilePath).ToHashSet(StringComparer.Ordinal);
        var result = new List<WaitForPersonWarning>();
        foreach (var asset in RepoAssetDetector.Detect(root))
        {
            var given = selected.Contains(asset.RelativePath)
                || (asset.Group == RepoAssetGroup.RulesAndInstructions && sources.Contains("rules"))
                || (asset.Group == RepoAssetGroup.SkillsAndCommands && sources.Contains("skills"));
            if (!given || asset.Group == RepoAssetGroup.McpConfigAndSettings) continue;

            string text;
            try { text = File.ReadAllText(System.IO.Path.Combine(root, asset.RelativePath)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }

            var normalized = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            var phrase = Phrases.FirstOrDefault(p => normalized.Contains(p, StringComparison.OrdinalIgnoreCase));
            if (phrase is not null) result.Add(new WaitForPersonWarning(asset.RelativePath, phrase));
        }
        return result;
    }
}
