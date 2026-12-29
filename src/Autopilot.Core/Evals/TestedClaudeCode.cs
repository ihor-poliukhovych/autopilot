using System.Text.RegularExpressions;

namespace Autopilot.Core.Evals;

/// <summary>
/// The range of Claude Code versions whose output Autopilot has fixtures and contract tests for
/// (<c>tests/Autopilot.ClaudeCode.Tests/Fixtures/versions/&lt;version&gt;</c>). Doctor warns outside it, because the
/// usage limit, sign-in and reset-time wording is read from the CLI's text. When a new version is tested, add its
/// fixture folder and raise <see cref="Newest"/>.
/// </summary>
public static partial class TestedClaudeCode
{
    /// <summary>The oldest tested version.</summary>
    public const string Oldest = "2.1.332";

    /// <summary>The newest tested version.</summary>
    public const string Newest = "2.1.332";

    /// <summary>The first Claude Code version with the hook field <c>onFailure</c> (ADR 0299).</summary>
    public const string OnFailureSince = "2.1.295";

    /// <summary>The doctor and run-start text for a version without <c>onFailure</c>.</summary>
    public const string HookFailureWarning =
        $"a failed or timed-out policy hook does not block the tool call with Claude Code older than {OnFailureSince}; the call goes on through the normal permission flow";

    /// <summary>True when the version text names a version older than <see cref="OnFailureSince"/>. Unknown text is false.</summary>
    public static bool LacksOnFailure(string? versionText) =>
        ParseVersion(versionText) is { } version && version < Version.Parse(OnFailureSince);

    /// <summary>Where an installed version stands against the tested range.</summary>
    public enum Position
    {
        /// <summary>The version text names no version.</summary>
        Unknown,

        /// <summary>Inside the tested range.</summary>
        Tested,

        /// <summary>Older than the oldest tested version.</summary>
        Older,

        /// <summary>Newer than the newest tested version.</summary>
        Newer,
    }

    /// <summary>The version in the output of <c>claude --version</c> ("2.1.332 (Claude Code)"), or null.</summary>
    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || VersionPattern().Match(text) is not { Success: true } match)
        {
            return null;
        }

        return Version.TryParse(match.Value, out var version) ? version : null;
    }

    /// <summary>Compares the output of <c>claude --version</c> with the tested range.</summary>
    public static Position Compare(string? versionText)
    {
        if (ParseVersion(versionText) is not { } version)
        {
            return Position.Unknown;
        }

        if (version < Version.Parse(Oldest))
        {
            return Position.Older;
        }

        return version > Version.Parse(Newest) ? Position.Newer : Position.Tested;
    }

    [GeneratedRegex(@"\d+\.\d+\.\d+(?:\.\d+)?")]
    private static partial Regex VersionPattern();
}
