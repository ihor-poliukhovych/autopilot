namespace Autopilot.Core.Tasks;

/// <summary>What on a task counts as the word of a person (ADR 0307).</summary>
public static class PersonAnswers
{
    /// <summary>
    /// True when the history holds a real answer of a person to a question of triage: an answered question (of the task or of
    /// the tracker), or a local answer as <c>task answer</c> and the Inbox record it. Any other comment is no answer.
    /// </summary>
    public static bool HasRealAnswer(IReadOnlyList<TaskQuestion> earlier, IReadOnlyList<string> localAnswers) =>
        EarlierAnswers.Answered(earlier).Count > 0
        || localAnswers.Any(a => a.StartsWith(EarlierAnswers.AnswerPrefix, StringComparison.Ordinal));

    /// <summary>True when a person wrote any comment: one that is not of Autopilot, of the research step or of the pool master.</summary>
    public static bool HasPersonComment(IEnumerable<TaskComment> comments)
    {
        string[] machines = ["autopilot", "research", PersonNotes.PoolMasterAuthor];
        return comments.Any(c => !machines.Contains(c.Author, StringComparer.OrdinalIgnoreCase));
    }
}
