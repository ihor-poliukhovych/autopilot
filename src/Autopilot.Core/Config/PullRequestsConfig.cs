using System.Text.RegularExpressions;

namespace Autopilot.Core.Config;

/// <summary><c>pullRequests</c>: what Autopilot does with the pull requests it opened. Everything is off by default.</summary>
public sealed record PullRequestsConfig
{
    public PullRequestFeedbackConfig Feedback { get; init; } = new();
}

/// <summary>
/// <c>pullRequests.feedback</c> (ADR 0200): review comments from allow-listed authors and red checks on the integration pull
/// request become tasks. Off by default; <see cref="Enabled"/> is the kill switch.
/// </summary>
public sealed partial record PullRequestFeedbackConfig
{
    public const int DefaultMaxRounds = 3;
    public const int MaxRoundsCeiling = 10;

    /// <summary>The kill switch. While false nothing is read from GitHub and nothing is written.</summary>
    public bool Enabled { get; init; }

    /// <summary>GitHub logins whose review comments may become tasks, kept by the owner. Empty (default): no comment is acted on.</summary>
    public IReadOnlyList<string> AllowedAuthors { get; init; } = [];

    /// <summary>Rounds (tasks) per pull request, 1 to 10. When the limit is reached nothing more is created.</summary>
    public int MaxRounds { get; init; } = DefaultMaxRounds;

    public static bool IsLogin(string? text) => !string.IsNullOrWhiteSpace(text) && LoginPattern().IsMatch(text.Trim());

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})(?:\[bot\])?$")]
    private static partial Regex LoginPattern();
}
