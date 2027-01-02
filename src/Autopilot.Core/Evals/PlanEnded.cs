using System.Text.RegularExpressions;
using Autopilot.Core.Pool;

namespace Autopilot.Core.Evals;

/// <summary>
/// A Claude sign-in whose plan ended or whose payment is due (ADR 0349). <c>claude auth status</c> still says signed in, but
/// every run fails at once. It is a fault of the sign-in and never of the task.
/// </summary>
public static partial class PlanEnded
{
    /// <summary>The plain-English reason shown for such a sign-in (pause, Inbox, report). Every error text of such a run starts with it.</summary>
    public const string Reason = "The plan of this Claude sign-in ended or a payment is due. Pay or renew it, or add another sign-in, then try again.";

    /// <summary>
    /// How long such a sign-in stays out before a run tries it again. Claude Code names no time, and only a payment changes the
    /// answer. A try costs one call that fails before its first turn, so half an hour is cheap and still brings a paid plan back soon.
    /// </summary>
    public static readonly TimeSpan RecheckWait = TimeSpan.FromMinutes(30);

    /// <summary>
    /// True when <paramref name="answer"/>, the answer of a Claude Code call that ended in an error, is the one about the plan. The
    /// caller checks the error flag: the same sentence in a good answer, a task text or a log is only a quote.
    /// </summary>
    public static bool IsClaudeAnswer(string? answer) => answer is not null && ClaudeAnswer().IsMatch(answer);

    /// <summary>The error text of such a run: the reason first, then what Claude Code said.</summary>
    public static string ErrorText(string answer) => $"{Reason} Claude Code said: {answer.Trim()}";

    /// <summary>
    /// True for an error text made by <see cref="ErrorText"/>, also behind Autopilot's own "… failed: ". It looks only at the
    /// start of the text, so a longer text that quotes the reason or Claude Code's sentence is not one.
    /// </summary>
    public static bool IsPlanEnded(string? message) => message is not null && ErrorStart().IsMatch(message);

    /// <summary>What a step that does not start during such a pause shows, for example "Paused: a Claude plan ended, tried again at 19:00".</summary>
    public static string PausedText(DateTimeOffset retryAt, TimeZoneInfo zone) =>
        $"Paused: a Claude plan ended, tried again at {PoolPause.ResetTime(retryAt, zone)}";

    [GeneratedRegex(@"\A\s*Claude Code can['’]t use your Claude subscription\b", RegexOptions.IgnoreCase)]
    private static partial Regex ClaudeAnswer();

    [GeneratedRegex(@"\A(?:[^\r\n""“”`]*\bfailed: )?The plan of this Claude sign-in ended or a payment is due\.")]
    private static partial Regex ErrorStart();
}
