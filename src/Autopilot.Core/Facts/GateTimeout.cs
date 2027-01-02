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
    /// <summary>The same infrastructure stop for a branch test run that was cut off (see <see cref="GateTimeout.CutOffMessage"/>).</summary>
    public static GateTimedOutException CutOff(string log) => new(GateTimeout.CutOffMessage("the branch"), log);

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

    private const string CutOffMarker = "The gate's test run was cut off";

    /// <summary>
    /// The message of a branch test run that ended without complete results (ADR 0052): the test command failed, yet its
    /// result files name no failed test or are fewer than the base's. The first time in a run this is an infrastructure stop
    /// like a timeout; the first sentence is the reason the pool shows.
    /// </summary>
    public static string CutOffMessage(string what) =>
        $"{CutOffMarker} while testing {what}: the test command ended without complete results (stopped, killed or crashed). "
        + "The change was not judged and no test count was compared: the gate runs again on the same commit.";

    private const string EnvironmentMarker = "The gate's base run failed twice because of the computer";

    /// <summary>
    /// The message of a base run that failed from the environment and again when it was repeated (ADR 0346): an infrastructure stop
    /// like a timeout; the first sentence is the reason the pool shows.
    /// </summary>
    public static string EnvironmentMessage(string cause) =>
        $"{EnvironmentMarker}, not because of the code: {cause}. "
        + "The change was not judged and nothing was compared: this is an infrastructure failure, not a task failure.";

    /// <summary>The first sentence of a gate timeout, cut-off or environment message, or null when <paramref name="message"/> is another error.</summary>
    public static string? Reason(string? message)
    {
        if (!string.IsNullOrEmpty(message) && message.Contains(CutOffMarker, StringComparison.Ordinal))
        {
            var cut = CutOffSentence().Match(message);
            return cut.Success ? cut.Value : CutOffMarker + ".";
        }

        if (!string.IsNullOrEmpty(message) && message.Contains(EnvironmentMarker, StringComparison.Ordinal))
        {
            var environment = EnvironmentSentence().Match(message);
            return environment.Success ? environment.Value : EnvironmentMarker + ".";
        }

        if (string.IsNullOrEmpty(message) || !message.Contains(Marker, StringComparison.Ordinal))
        {
            return null;
        }

        var match = Sentence().Match(message);
        return match.Success ? match.Value : Marker + " the configured time.";
    }

    [GeneratedRegex(@"The gate timed out after \d+ minutes[^.]*\.", RegexOptions.CultureInvariant)]
    private static partial Regex Sentence();

    [GeneratedRegex(@"The gate's test run was cut off[^.]*\.", RegexOptions.CultureInvariant)]
    private static partial Regex CutOffSentence();

    [GeneratedRegex(@"The gate's base run failed twice because of the computer[^.]*\.", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentSentence();
}
