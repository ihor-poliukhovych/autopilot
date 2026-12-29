using System.Text;

namespace Autopilot.Core.Tasks;

/// <summary>One question triage asked a person, with the answer it got (null while it is open).</summary>
public sealed record TaskQuestion(string Question, DateTimeOffset AskedAt, string? Answer, DateTimeOffset? AnsweredAt);

/// <summary>
/// The questions of a local task and their answers, and the check whether a new question was answered already (D-069).
/// The questions come from the task's history (each needs-human triage is one) and the answers from the comments that
/// start with <see cref="AnswerPrefix"/>: the first one after a question, before the next question, answers it.
/// </summary>
public static class EarlierAnswers
{
    public const string AnswerPrefix = "Answer to the triage question:";

    /// <summary>
    /// The author of the history line when the pool master rewrites a task's text (budget end). Unlike its appended answer lines
    /// (author "pool master"), a rewrite is a new text, so it ends a person's answer for the security rule.
    /// </summary>
    public const string MasterRewriteAuthor = "pool master (rewrite)";

    /// <summary>How long an answer counts for the "asked again" card.</summary>
    public static readonly TimeSpan AskedAgainWindow = TimeSpan.FromDays(7);

    public static IReadOnlyList<TaskQuestion> Questions(IReadOnlyList<TaskHistoryEntry> history, IReadOnlyList<TaskComment> comments)
    {
        var asked = history
            .Where(e => e.Kind == LocalTaskService.HistoryKind.Triage && e.Summary.Contains("needs-human", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(e.Detail))
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).ToList();
        var answers = comments.Where(c => c.Body.StartsWith(AnswerPrefix, StringComparison.Ordinal))
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id).ToList();
        var result = new List<TaskQuestion>();
        for (var i = 0; i < asked.Count; i++)
        {
            var from = asked[i].CreatedAt;
            DateTimeOffset? until = i + 1 < asked.Count ? asked[i + 1].CreatedAt : null;
            var answer = answers.FirstOrDefault(a => a.CreatedAt >= from && (until is null || a.CreatedAt < until));
            result.Add(new TaskQuestion(asked[i].Detail!.Trim(), from, answer?.Body[AnswerPrefix.Length..].Trim(), answer?.CreatedAt));
        }

        return result;
    }

    /// <summary>
    /// When the newest answer a person recorded (<c>TriageAnswer.Record</c>: the Inbox, <c>task answer</c>) was written, or null when
    /// there is none or the text was changed by someone else after it. The pool master writes no such comment, so its answers never count.
    /// </summary>
    public static DateTimeOffset? PersonDecidedAt(IReadOnlyList<TaskComment> comments, IReadOnlyList<TaskHistoryEntry> history)
    {
        var answer = comments.Where(c => c.Body.StartsWith(AnswerPrefix, StringComparison.Ordinal) && !string.Equals(c.Author, "pool master", StringComparison.Ordinal))
            .OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id).FirstOrDefault();
        if (answer is null)
        {
            return null;
        }

        // The answer's own text update comes right after its comment; a later edit is a new text, except the master's appended answer lines (a master rewrite is not skipped).
        var changed = history.Any(e => e.Kind == LocalTaskService.HistoryKind.Updated
            && e.CreatedAt > answer.CreatedAt.AddSeconds(5)
            && !e.Summary.EndsWith("by pool master.", StringComparison.Ordinal)
            && (e.Summary.StartsWith("Text changed by ", StringComparison.Ordinal)
                || e.Summary.StartsWith("Updated by ", StringComparison.Ordinal)
                || e.Summary.StartsWith("Updated from ", StringComparison.Ordinal)));
        return changed ? null : answer.CreatedAt;
    }

    /// <summary>The answered questions of a task, oldest first.</summary>
    public static IReadOnlyList<TaskQuestion> Answered(IEnumerable<TaskQuestion> questions) =>
        [.. questions.Where(q => !string.IsNullOrWhiteSpace(q.Answer) && q.AnsweredAt is not null).OrderBy(q => q.AnsweredAt)];

    /// <summary>
    /// The newest answered question that the new question repeats: the same text, or one of its options is the option the
    /// answer chose (an answer saved from the page reads "Option A: &lt;option text&gt;"). Null when none matches.
    /// </summary>
    public static TaskQuestion? Match(string reason, IReadOnlyList<string>? options, IEnumerable<TaskQuestion> answered, DateTimeOffset? notBefore = null)
    {
        var question = Normalize(reason);
        var offered = (options ?? []).Select(Normalize).Where(o => o.Length > 0).ToHashSet(StringComparer.Ordinal);
        foreach (var earlier in answered.Where(q => !string.IsNullOrWhiteSpace(q.Answer) && (notBefore is null || q.AnsweredAt >= notBefore))
                     .OrderByDescending(q => q.AnsweredAt))
        {
            if (question.Length > 0 && Normalize(Pipeline.UnansweredSecurityTask.ModelText(earlier.Question)) == question)
            {
                return earlier;
            }

            if (ChosenOption(earlier.Answer!) is { Length: > 0 } chosen && offered.Contains(chosen))
            {
                return earlier;
            }
        }

        return null;
    }

    /// <summary>The text of the option an answer picked, normalized, or null for a free-text answer.</summary>
    private static string? ChosenOption(string answer)
    {
        var first = answer.Split('\n', 2)[0].Trim();
        if (!first.StartsWith("Option ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var colon = first.IndexOf(':', StringComparison.Ordinal);
        return colon < 0 ? null : Normalize(first[(colon + 1)..]);
    }

    private static string Normalize(string? text)
    {
        var result = new StringBuilder();
        var space = true;
        foreach (var c in text ?? string.Empty)
        {
            if (char.IsLetterOrDigit(c))
            {
                result.Append(char.ToLowerInvariant(c));
                space = false;
            }
            else if (!space)
            {
                result.Append(' ');
                space = true;
            }
        }

        return result.ToString().Trim();
    }
}
