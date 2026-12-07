using System.Text.RegularExpressions;

namespace Autopilot.Core.Config;

/// <summary><c>intake</c>: where tasks come from besides a person. Everything is off by default.</summary>
public sealed record IntakeConfig
{
    public GithubIntakeConfig Github { get; init; } = new();
}

/// <summary>
/// <c>intake.github</c>: open issues of one public repository become tasks in the Inbox. Read with the gh CLI the
/// person is signed in with, or the public REST API; no secret is stored. The intake only reads GitHub; the one write
/// is the comment and close of <see cref="CloseOnMerge"/>, off by default (ADR 0062).
/// </summary>
public sealed partial record GithubIntakeConfig
{
    public const int DefaultIntervalMinutes = 30;
    public const int MinIntervalMinutes = 5;
    public const int MaxIntervalMinutes = 24 * 60;

    public bool Enabled { get; init; }

    /// <summary>The repository as <c>owner/name</c>. Null or blank: nothing is read.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Repository { get; init; }

    /// <summary>An issue is taken in when it carries at least one of these labels.</summary>
    public IReadOnlyList<string> Labels { get; init; } = ["bug", "enhancement"];

    /// <summary>How often the pool loop looks, while the pool runs.</summary>
    public int IntervalMinutes { get; init; } = DefaultIntervalMinutes;

    /// <summary>
    /// Comment on the issue and close it when its task is merged to main. Writes with the gh sign-in.
    /// No effect yet: nothing calls <c>GitHubIssueCloseOnMerge</c>.
    /// </summary>
    public bool CloseOnMerge { get; init; }

    public static bool IsRepository(string? text) => !string.IsNullOrWhiteSpace(text) && RepositoryPattern().IsMatch(text.Trim());

    public static bool IsLabel(string? text) => !string.IsNullOrWhiteSpace(text) && LabelPattern().IsMatch(text.Trim());

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,99}/[A-Za-z0-9_][A-Za-z0-9_.-]{0,99}$")]
    private static partial Regex RepositoryPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9 _.:/-]{0,49}$")]
    private static partial Regex LabelPattern();
}
