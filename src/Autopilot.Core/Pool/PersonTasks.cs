using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pool;

/// <summary>
/// Tasks labelled <c>person</c> are work only a person can do (record a video, run timings, change a protected setting).
/// The pool never takes one and triage never runs on one: the Inbox lists them apart, once, in its "For you" section.
/// </summary>
public static class PersonTasks
{
    public const string Label = OptionAction.PersonLabel;

    /// <summary>True when the labels hold <c>person</c> (the label alone; the text of the task does not count).</summary>
    public static bool HasLabel(IEnumerable<string>? labels) =>
        (labels ?? []).Contains(OptionAction.PersonLabel, StringComparer.OrdinalIgnoreCase);

    /// <summary>The sentence that says why the pool did not take the task.</summary>
    public static string Refusal(string id) =>
        $"Task {id} is labelled \"{OptionAction.PersonLabel}\": only a person can do it, so it is not added to the pool. It is listed in the Inbox under \"For you\".";

    /// <summary>The sentence the pool run records when it takes a person task out of the queue.</summary>
    public const string DroppedDetail = "Removed from the pool: the task is labelled person.";
}
