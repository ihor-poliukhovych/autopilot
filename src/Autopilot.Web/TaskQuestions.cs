using Autopilot.Core.Tasks;

namespace Autopilot.Web;

/// <summary>One question triage asked a person, with the answer it got (null while it is open).</summary>
public sealed record TaskQuestion(string Question, DateTimeOffset AskedAt, string? Answer, DateTimeOffset? AnsweredAt);

/// <summary>
/// The questions of a local task from its history (D-046): each needs-human triage is a question, and the first
/// "Answer to the triage question" comment after it, before the next question, is its answer.
/// </summary>
public static class TaskQuestions
{
    public const string AnswerPrefix = "Answer to the triage question:";

    public static IReadOnlyList<TaskQuestion> Of(IReadOnlyList<TaskHistoryEntry> history, IReadOnlyList<TaskComment> comments)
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

    /// <summary>The questions of a task in the project, or none for a tracker task or an unknown one.</summary>
    public static IReadOnlyList<TaskQuestion> For(ProjectScope scope, string id) =>
        scope.LocalTasks is { } tasks && int.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number)
            && tasks.Show(number) is { } detail
            ? Of(detail.History, detail.Comments)
            : [];
}
