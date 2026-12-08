namespace Autopilot.Core.Triage;

/// <summary>
/// The message of the triage step when the text of a work item changed after it was triaged (task 907). The pool reads it
/// to triage the task again by itself instead of parking it for a person.
/// </summary>
public static class StaleTriageText
{
    private const string Marker = "changed since it was triaged.";

    public static string Message(string id) =>
        $"The text of work item {id} changed since it was triaged. Run 'autopilot triage {id}' again.";

    /// <summary>True when <paramref name="message"/> is the message of <see cref="Message"/> for some id.</summary>
    public static bool Is(string? message) =>
        message is not null && message.StartsWith("The text of work item ", StringComparison.Ordinal)
        && message.Contains(Marker, StringComparison.Ordinal);
}
