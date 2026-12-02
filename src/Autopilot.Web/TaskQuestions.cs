using Autopilot.Core.Tasks;

namespace Autopilot.Web;

/// <summary>
/// The questions of a local task from its history (D-046): each needs-human triage is a question, and the first
/// "Answer to the triage question" comment after it, before the next question, is its answer (see <see cref="EarlierAnswers"/>).
/// </summary>
public static class TaskQuestions
{
    public const string AnswerPrefix = EarlierAnswers.AnswerPrefix;

    public static IReadOnlyList<TaskQuestion> Of(IReadOnlyList<TaskHistoryEntry> history, IReadOnlyList<TaskComment> comments) =>
        EarlierAnswers.Questions(history, comments);

    /// <summary>The questions of a task in the project, or none for a tracker task or an unknown one.</summary>
    public static IReadOnlyList<TaskQuestion> For(ProjectScope scope, string id) =>
        scope.LocalTasks is { } tasks && int.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number)
            && tasks.Show(number) is { } detail
            ? Of(detail.History, detail.Comments)
            : [];
}
