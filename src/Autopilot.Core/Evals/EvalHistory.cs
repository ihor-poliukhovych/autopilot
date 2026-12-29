using System.Text.Json;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Evals;

/// <summary>A question of triage and the answer a person gave to it.</summary>
public sealed record EvalAnsweredQuestion(string Question, string Answer);

/// <summary>
/// The "history" of an eval case: what a person already said on its task. It reaches the pipeline through the same inputs
/// as the answers and comments of a real task, so the triage prompt and the hold before the merge are built by the same code.
/// </summary>
public sealed record EvalHistory(IReadOnlyList<EvalAnsweredQuestion> Answered, IReadOnlyList<string> Comments)
{
    /// <summary>The pipeline options of one run of the case, with this history as the answers and comments of its task.</summary>
    public AutopilotPipelineOptions ApplyTo(AutopilotPipelineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        // Only the order matters: the prompt lists the answers oldest first, as the case lists them.
        IReadOnlyList<TaskQuestion> questions = [.. Answered.Select((q, i) => new TaskQuestion(
            q.Question, DateTimeOffset.UnixEpoch.AddMinutes(i), q.Answer, DateTimeOffset.UnixEpoch.AddMinutes(i)))];
        return options with
        {
            EarlierQuestions = _ => questions,
            LocalAnswers = _ => Comments,
            PersonCommented = _ => Comments.Count > 0,
        };
    }

    // A misspelled name is a problem, not ignored: the case would otherwise run without its history and still be graded.
    internal static EvalHistory? Parse(JsonElement history, List<string> problems)
    {
        if (history.ValueKind != JsonValueKind.Object)
        {
            problems.Add("\"history\" must be an object with \"answered\" and \"comments\".");
            return null;
        }

        CheckNames(history, "history", ["answered", "comments"], problems);

        var answered = new List<EvalAnsweredQuestion>();
        foreach (var entry in Items(history, "answered", problems))
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                problems.Add("Each entry of \"history.answered\" must be { \"question\": \"...\", \"answer\": \"...\" }.");
                continue;
            }

            CheckNames(entry, "history.answered", ["question", "answer"], problems);
            var question = EvalCaseLoader.TryGetProperty(entry, "question", out var q) ? Text(q) : null;
            var answer = EvalCaseLoader.TryGetProperty(entry, "answer", out var a) ? Text(a) : null;
            if (question is null || answer is null)
            {
                problems.Add("Each entry of \"history.answered\" needs a \"question\" and an \"answer\" that are not empty.");
                continue;
            }

            answered.Add(new(question, answer));
        }

        var comments = new List<string>();
        foreach (var entry in Items(history, "comments", problems))
        {
            if (Text(entry) is { } comment)
            {
                comments.Add(comment);
            }
            else
            {
                problems.Add("Each entry of \"history.comments\" must be a text that is not empty.");
            }
        }

        return new EvalHistory(answered, comments);
    }

    private static string? Text(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;

    private static IEnumerable<JsonElement> Items(JsonElement history, string name, List<string> problems)
    {
        if (!EvalCaseLoader.TryGetProperty(history, name, out var value))
        {
            return [];
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            problems.Add($"\"history.{name}\" must be a list.");
            return [];
        }

        return value.EnumerateArray();
    }

    private static void CheckNames(JsonElement element, string where, string[] known, List<string> problems)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (!known.Contains(property.Name, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add($"\"{where}\" has an unknown name \"{property.Name}\". Use only: {string.Join(", ", known)}.");
            }
        }
    }
}
