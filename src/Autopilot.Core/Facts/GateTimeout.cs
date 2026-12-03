using System.Globalization;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Facts;

/// <summary>
/// The error the gate ends with when a build, setup or test command runs out of <c>gate.commandTimeoutMinutes</c>. It is an
/// infrastructure stop (a slow or loaded machine), not a verdict on the change: no finding is made, no retry is used, and the
/// pool puts the task back and pauses like for any other infrastructure error.
/// </summary>
public sealed class GateTimedOutException(string message, string log) : Exception(message)
{
    /// <summary>The gate log up to the timeout, for the run folder.</summary>
    public string Log { get; } = log;
}

/// <summary>The text of the gate timeout error and the way to recognise it in a failure message.</summary>
public static partial class GateTimeout
{
    private const string Marker = "The gate timed out after";

    /// <summary>The message of the error. The first sentence is the reason the pool shows.</summary>
    public static string Message(TimeSpan limit, string what) =>
        $"{Marker} {(int)Math.Round(limit.TotalMinutes)} minutes while building or testing {what} (gate.commandTimeoutMinutes). "
        + "The change was not judged: this is the machine being too slow, not a task failure.";

    /// <summary>The first sentence of a gate timeout message, or null when <paramref name="message"/> is another error.</summary>
    public static string? Reason(string? message)
    {
        if (string.IsNullOrEmpty(message) || !message.Contains(Marker, StringComparison.Ordinal))
        {
            return null;
        }

        var match = Sentence().Match(message);
        return match.Success ? match.Value : Marker + " the configured time.";
    }

    [GeneratedRegex(@"The gate timed out after \d+ minutes[^.]*\.", RegexOptions.CultureInvariant)]
    private static partial Regex Sentence();
}
