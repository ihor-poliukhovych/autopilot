using System.Text.RegularExpressions;

namespace Autopilot.Core.Pool;

/// <summary>
/// Why a task the pool master answered still waits for a person: how often the master answered it, its last answer,
/// why that answer does not unblock the task, and what a person must do. <paramref name="Stopped"/>: the master
/// answered as often as it may and does not answer again.
/// </summary>
public sealed record MasterAnswerDiagnosis(int Answers, string LastAnswer, DateTimeOffset LastAnswerAt, bool Stopped, string Why, string PersonMust);

/// <summary>Builds <see cref="MasterAnswerDiagnosis"/> from the master's decisions and the park reason or question. Code only, no agent.</summary>
public static partial class MasterAnswerDiagnoses
{
    private const int TextMax = 300;

    private static readonly string[] TriageSays = ["Triage says needs-human: ", "Triage says: "];

    /// <summary>
    /// The diagnosis of one task, or null when the master never answered it. <paramref name="parkReason"/> is the park
    /// of the task, if any; <paramref name="question"/> is the question triage asks now, if any.
    /// </summary>
    public static MasterAnswerDiagnosis? For(string workItemId, IEnumerable<PoolDecision> decisions, string? parkReason, string? question)
    {
        ArgumentNullException.ThrowIfNull(decisions);
        var answers = decisions
            .Where(d => d.WorkItemId == workItemId && d.Kind == DecisionKinds.Answer && d.RevertedAt is null && d.Question != ParkedEndings.EndingQuestion)
            .OrderBy(d => d.CreatedAt).ThenBy(d => d.Id)
            .ToList();
        if (answers.Count == 0)
        {
            return null;
        }

        var last = answers[^1];
        var park = parkReason is null ? null : ParkTexts.Original(parkReason);
        var stopped = park?.StartsWith(ParkTexts.MasterStoppedPrefix, StringComparison.Ordinal) == true;
        var afterAnswer = stopped || park?.StartsWith(ParkTexts.StillNotReadyPrefix, StringComparison.Ordinal) == true;
        var triage = (afterAnswer ? TriageText(park!) : null) ?? question ?? park ?? string.Empty;

        var why = afterAnswer
            ? $"After the answer triage still says needs-human: {Short(FirstSentence(triage))}"
            : $"Triage asked again after the master's answer: {Short(FirstSentence(triage))}";
        var ask = LastQuestion(triage);
        var must = ask is not null
            ? $"Decide: {Short(ask)} Then answer it, close the task, or take it yourself."
            : "Answer the question, close the task, or take it yourself: the master's answer cannot unblock it.";
        return new MasterAnswerDiagnosis(answers.Count, Short(last.Answer), last.CreatedAt, stopped, why, must);
    }

    /// <summary>One line for <c>pool parked</c> and logs.</summary>
    public static string Line(MasterAnswerDiagnosis diagnosis, TimeZoneInfo? zone = null)
    {
        ArgumentNullException.ThrowIfNull(diagnosis);
        var at = TimeZoneInfo.ConvertTime(diagnosis.LastAnswerAt, zone ?? TimeZoneInfo.Local);
        var times = diagnosis.Answers == 1 ? "once" : $"{diagnosis.Answers} times";
        return $"The master answered {times}{(diagnosis.Stopped ? " and stopped" : string.Empty)}. Last answer ({at:yyyy-MM-dd HH:mm}): {diagnosis.LastAnswer} "
            + $"Why it is still here: {diagnosis.Why} You: {diagnosis.PersonMust}";
    }

    private static string? TriageText(string park)
    {
        foreach (var marker in TriageSays)
        {
            var at = park.IndexOf(marker, StringComparison.Ordinal);
            if (at >= 0)
            {
                return park[(at + marker.Length)..];
            }
        }

        return null;
    }

    private static string FirstSentence(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        var match = SentenceEnd().Match(line);
        return match.Success ? line[..(match.Index + 1)] : line;
    }

    // The last sentence that asks something: what a person decides.
    private static string? LastQuestion(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        var end = line.LastIndexOf('?');
        if (end < 0)
        {
            return null;
        }

        var start = SentenceEnd().Matches(line[..end]).LastOrDefault() is { } before ? before.Index + 1 : 0;
        return line[start..(end + 1)].Trim();
    }

    private static string Short(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= TextMax ? line : line[..(TextMax - 1)] + "…";
    }

    [GeneratedRegex(@"[.!?](?=\s)")]
    private static partial Regex SentenceEnd();
}
