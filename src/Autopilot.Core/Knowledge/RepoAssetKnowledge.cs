using Autopilot.Core.Config;
using Autopilot.Core.Onboarding;

namespace Autopilot.Core.Knowledge;

/// <summary>
/// Turns a repository's own agent assets into knowledge entries when the project opted in (<c>repoAssets</c>).
/// Rules and instructions become always-on <c>rule</c> entries. Skills, commands and agents become
/// <c>skill</c> entries that carry only a title and a description: the full file is loaded by its path.
/// MCP config and settings files never produce entries. Read-only.
/// </summary>
public static class RepoAssetKnowledge
{
    /// <summary>
    /// The entries for the project's <c>repoAssets</c> value plus the files a person selected one by one
    /// (<paramref name="selectedFiles"/>, <c>repoAssetFiles</c>). A selected file counts only when the detector finds it as a
    /// rules or skills asset, so a path can never reach MCP config, settings or a file outside the repository.
    /// </summary>
    public static IReadOnlyList<KbEntry> Build(string root, string repoAssets, IReadOnlyList<string>? selectedFiles = null)
    {
        // Throws for an unknown value, like everywhere else repoAssets is read.
        var sources = RepoAssets.AllowedSources(repoAssets);
        var selected = (selectedFiles ?? []).Select(RepoAssets.NormalizeFilePath).ToHashSet(StringComparer.Ordinal);
        if (sources.Count == 0 && selected.Count == 0) return [];

        var entries = new List<KbEntry>();
        foreach (var asset in RepoAssetDetector.Detect(root))
        {
            var picked = selected.Contains(asset.RelativePath);
            if (asset.Group == RepoAssetGroup.RulesAndInstructions && (picked || sources.Contains("rules")))
                entries.Add(Rule(root, asset));
            else if (asset.Group == RepoAssetGroup.SkillsAndCommands && (picked || sources.Contains("skills")))
                entries.Add(Skill(root, asset));
        }
        return entries.OrderBy(e => e.Path, StringComparer.Ordinal).ToList();
    }

    private static KbEntry Rule(string root, RepoAsset asset) => new()
    {
        Path = asset.RelativePath,
        Title = asset.RelativePath,
        Kind = "rule",
        Always = true,
        Body = Read(root, asset.RelativePath),
    };

    private static KbEntry Skill(string root, RepoAsset asset)
    {
        var lines = Read(root, asset.RelativePath).TrimStart('﻿').Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        string? name = null, description = null;
        var bodyStart = 0;
        if (lines[0].TrimEnd() == "---")
        {
            var end = Array.FindIndex(lines, 1, l => l.TrimEnd() == "---");
            if (end > 0)
            {
                bodyStart = end + 1;
                foreach (var line in lines[1..end])
                {
                    var colon = line.IndexOf(':');
                    if (colon <= 0 || char.IsWhiteSpace(line[0])) continue;
                    var key = line[..colon].Trim();
                    var value = Unquote(line[(colon + 1)..].Trim());
                    if (value.Length == 0) continue;
                    if (key.Equals("name", StringComparison.OrdinalIgnoreCase) || key.Equals("title", StringComparison.OrdinalIgnoreCase)) name ??= value;
                    else if (key.Equals("description", StringComparison.OrdinalIgnoreCase)) description ??= value;
                }
            }
        }

        description ??= lines[bodyStart..].Select(l => l.Trim().TrimStart('#').Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        var fileName = asset.RelativePath[(asset.RelativePath.LastIndexOf('/') + 1)..];
        return new KbEntry
        {
            Path = asset.RelativePath,
            Title = name ?? System.IO.Path.GetFileNameWithoutExtension(fileName),
            Kind = "skill",
            Body = description,
        };
    }

    private static string Read(string root, string rel)
    {
        try { return File.ReadAllText(System.IO.Path.Combine(root, rel)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    private static string Unquote(string s) => s.Length >= 2 && s[0] == s[^1] && (s[0] == '"' || s[0] == '\'') ? s[1..^1] : s;
}
