using System.Globalization;
using Autopilot.Core.Config;
using Autopilot.Core.Onboarding;

namespace Autopilot.Cli.Commands;

/// <summary>
/// The repoAssets part of <c>project add</c>: lists the repository's own agent assets and asks, per group,
/// whether agent runs may see them. Reads the repository only. The default answer is no; MCP config and
/// settings are listed but never offered.
/// </summary>
internal static class RepoAssetsPrompt
{
    /// <summary>What a person chose: the <c>repoAssets</c> group value and the files chosen one by one (<c>repoAssetFiles</c>).</summary>
    public sealed record Choice(string Value, IReadOnlyList<string> Files);

    public static async Task<Choice> AskAsync(string repoFolder, bool mayAsk, CliContext context, CancellationToken ct)
    {
        var assets = RepoAssetDetector.Detect(repoFolder);
        if (assets.Count == 0)
        {
            return new Choice(RepoAssets.None, []);
        }

        var output = context.Out;
        await output.WriteLineAsync("Agent files found in the repository (relative path, size, group):").ConfigureAwait(false);
        foreach (var asset in assets)
        {
            await output.WriteLineAsync($"  {asset.RelativePath}  {FormatSize(asset.SizeBytes)}  {GroupName(asset.Group)}").ConfigureAwait(false);
        }

        if (assets.Any(a => a.Group == RepoAssetGroup.McpConfigAndSettings))
        {
            await output.WriteLineAsync("MCP config and settings files are listed only: they are never applied, whatever you choose.").ConfigureAwait(false);
        }

        var hasRules = assets.Any(a => a.Group == RepoAssetGroup.RulesAndInstructions);
        var hasSkills = assets.Any(a => a.Group == RepoAssetGroup.SkillsAndCommands);
        if (!mayAsk || !hasRules)
        {
            await output.WriteLineAsync($"repoAssets: {RepoAssets.None} (agent runs do not see these files).").ConfigureAwait(false);
            await output.WriteLineAsync().ConfigureAwait(false);
            return new Choice(RepoAssets.None, []);
        }

        await output.WriteLineAsync("No project rule reaches the agent until you select one.").ConfigureAwait(false);
        await output.WriteLineAsync().ConfigureAwait(false);
        await output.WriteLineAsync(RepoAssets.PromptInjectionWarning).ConfigureAwait(false);
        var result = RepoAssets.None;
        if (await AskYesNoAsync("Let agent runs see the rules and instructions files? [y/N] ", context, ct).ConfigureAwait(false))
        {
            result = RepoAssets.Rules;
            if (hasSkills && await AskYesNoAsync("Also let agent runs see the skills and commands files? [y/N] ", context, ct).ConfigureAwait(false))
            {
                result = RepoAssets.RulesAndSkills;
            }
        }

        var files = new List<string>();
        if (result == RepoAssets.None
            && await AskYesNoAsync("Choose single files instead? [y/N] ", context, ct).ConfigureAwait(false))
        {
            foreach (var asset in assets.Where(a => a.Group != RepoAssetGroup.McpConfigAndSettings))
            {
                if (await AskYesNoAsync($"  Let agent runs see {asset.RelativePath} ({FormatSize(asset.SizeBytes)}, {GroupName(asset.Group)})? [y/N] ", context, ct).ConfigureAwait(false))
                {
                    files.Add(asset.RelativePath);
                }
            }
        }

        await output.WriteLineAsync($"repoAssets: {result}").ConfigureAwait(false);
        if (files.Count > 0)
        {
            await output.WriteLineAsync($"repoAssetFiles: {string.Join(", ", files)}").ConfigureAwait(false);
        }

        await output.WriteLineAsync().ConfigureAwait(false);
        return new Choice(result, files);
    }

    private static async Task<bool> AskYesNoAsync(string question, CliContext context, CancellationToken ct)
    {
        await context.Out.WriteAsync(question).ConfigureAwait(false);
        var answer = (await context.In.ReadLineAsync(ct).ConfigureAwait(false))?.Trim();
        await context.Out.WriteLineAsync().ConfigureAwait(false);
        return string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) || string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase);
    }

    private static string GroupName(RepoAssetGroup group) => group switch
    {
        RepoAssetGroup.RulesAndInstructions => "rules and instructions",
        RepoAssetGroup.SkillsAndCommands => "skills and commands",
        _ => "MCP config and settings (not selectable)",
    };

    private static string FormatSize(long bytes) => bytes < 1024
        ? $"{bytes} B"
        : string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB");
}
