using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// ADR 0312: a task with the label <c>security</c> goes to no agent that works on it until a person answered. Whether one
/// did is read here from the task history, never from the text of a model; a history that cannot be read counts as no answer.
/// </summary>
internal static class UnansweredSecurityTask
{
    private const string Start = "Needs a person: this task has the label security, and ";
    private const string Wrote = "What triage wrote (not an answer of a person):\n";

    /// <summary>Why the task waits for a person; <paramref name="HistoryRead"/> is false when the history could not be read.</summary>
    public sealed record Hold(string Reason, bool HistoryRead);

    /// <summary>Null when the task may go to an agent: it has no security label, or its history holds a person's answer.</summary>
    public static Hold? Check(WorkItem item, AutopilotPipelineOptions options)
    {
        if (!SecurityTask.IsLabelled(item.Labels))
        {
            return null;
        }

        try
        {
            if (PersonAnswers.HasRealAnswer(options.EarlierQuestions?.Invoke(item.Id) ?? [], options.LocalAnswers?.Invoke(item.Id) ?? []))
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new Hold(Start + "its history could not be read, so whether a person answered is not known. Run 'autopilot doctor', then try again.", false);
        }

        return new Hold(Start + "no answer of a person was found in its history. " + WayToAnswer(item.Id, options), true);
    }

    // What a person can do depends on where the task comes from, behind the wrappers a run puts around the source.
    private static string WayToAnswer(string id, AutopilotPipelineOptions options)
    {
        var source = options.WorkItems;
        while (true)
        {
            if (source is PoolNotesWorkItemSource notes)
            {
                source = notes.Inner;
            }
            else if (source is LocalTriageRecordingSource recording)
            {
                source = recording.Inner;
            }
            else
            {
                break;
            }
        }

        if (source is LocalWorkItemSource)
        {
            return "A task file keeps no history. Load the files into a registered project ('autopilot project add' when the folder is not one yet, "
                + "then 'autopilot task import-files'), then run 'autopilot triage <number>' and 'autopilot task answer <number> --note \"...\"'.";
        }

        if (options.EarlierQuestions is null && options.LocalAnswers is null)
        {
            return "The answer of a person is read from the history of a registered project, and this folder is not one. Register it with "
                + "'autopilot project add', import the item ('autopilot ado import'), then run 'autopilot triage <id>' and "
                + "'autopilot task answer <id> --note \"...\"'.";
        }

        return $"Answer with 'autopilot task answer {id} --note \"...\"' or in the Inbox. A task of the HTTP task source is also answered by a "
            + "comment written there after this question was posted to it. A comment in another tracker is not read; when Autopilot has no "
            + "copy of the tracker item yet, import it first ('autopilot ado import').";
    }

    /// <summary>
    /// The held result: needs-human with the reason first, then what the model wrote, marked as not being an answer. Its
    /// question and options stay for the person; what would let an agent start (criteria, plan, paths) is dropped.
    /// </summary>
    public static TriageResult Apply(TriageResult model, Hold hold)
    {
        var reason = hold.Reason + "\n\n" + Wrote + model.Reason;
        return model.Label == TriageLabel.NeedsHuman
            ? model with { Reason = reason }
            : model with
            {
                Label = TriageLabel.NeedsHuman,
                Reason = reason,
                AcceptanceCriteria = [],
                Risk = RiskLevel.High,
                DetailedDescription = null,
                WritePaths = null,
                Slices = null,
                TaskPaths = null,
                AlreadyDone = false,
            };
    }

    /// <summary>The model's part of a stored reason, so a question triage asks again is still recognised.</summary>
    public static string ModelText(string reason) =>
        reason.StartsWith(Start, StringComparison.Ordinal) && reason.IndexOf(Wrote, StringComparison.Ordinal) is var at && at >= 0
            ? reason[(at + Wrote.Length)..]
            : reason;
}
