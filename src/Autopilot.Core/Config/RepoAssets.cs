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
}
