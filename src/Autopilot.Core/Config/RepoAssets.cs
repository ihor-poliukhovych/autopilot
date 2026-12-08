namespace Autopilot.Core.Config;

/// <summary>
/// Values of the <c>repoAssets</c> project setting: which of a repository's own agent assets
/// (CLAUDE.md, skills...) an agent run may see. The default is <see cref="None"/>.
/// See docs/REPO-ASSETS.md.
/// </summary>
public static class RepoAssets
{
    public const string None = "none";
    public const string Rules = "rules";
    public const string RulesAndSkills = "rules+skills";

    public static IReadOnlyList<string> All { get; } = [None, Rules, RulesAndSkills];

    /// <summary>
    /// Shown by the UI and the CLI wherever a person can turn repository assets on: these files are
    /// instructions from the repository, so a hostile or careless file can steer the agent (prompt injection).
    /// </summary>
    public const string PromptInjectionWarning =
        "These files are instructions from the repository. The agent will read them and may follow them, "
        + "so a file written by someone else (or changed in a pull request) can try to steer the agent: this is prompt injection. "
        + "Turn this on only for repositories you trust and review changes to these files like code.";

    /// <summary>
    /// The kinds of repository assets an agent run may see for a value. Never contains MCP config or
    /// settings files: those can run commands and are never applied automatically, whatever the value.
    /// </summary>
    public static IReadOnlyList<string> AllowedSources(string value) => value switch
    {
        None => [],
        Rules => ["rules"],
        RulesAndSkills => ["rules", "skills"],
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, $"Unknown repoAssets value. Use one of: {string.Join(", ", All)}."),
    };

    /// <summary>The most single files that can be selected in <c>repoAssetFiles</c>.</summary>
    public const int MaxFiles = 100;

    /// <summary>
    /// Whether a value of <c>repoAssetFiles</c> is a plain path inside the repository: relative, no "..", no drive,
    /// no control characters. Whether the file exists and is an agent asset is decided when the files are read.
    /// </summary>
    public static bool IsValidFilePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 260 || path.Any(char.IsControl)) return false;
        if (path.StartsWith('/') || path.StartsWith('\\') || path.Contains(':')) return false;
        return !path.Replace('\\', '/').Split('/').Any(part => part is ".." or "." or "");
    }

    /// <summary>The path as stored: forward slashes, no surrounding blanks.</summary>
    public static string NormalizeFilePath(string path) => path.Trim().Replace('\\', '/');
}
