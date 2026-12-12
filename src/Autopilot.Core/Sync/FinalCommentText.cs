using Autopilot.Core.Config;

namespace Autopilot.Core.Sync;

/// <summary>
/// The built-in final comment of a tracker item (ADR 0138): what was done, the pull request, the commit, the changed files and how to
/// check, one paragraph per line. Plain code with fixed wording per language; it never names the tool unless the signature asks for it,
/// and never mentions an agent, a budget, a pool, an inbox or a slot.
/// </summary>
public static class FinalCommentText
{
    public const string AutopilotSignature = "Written by Autopilot";

    public const int MaxSummaryChars = 1500;
    public const int MaxTestingItems = 8;
    public const int MaxFiles = 15;
    public const int MaxLineChars = 300;

    private sealed record Words(string Done, string PullRequest, string Commit, string Files, string Check, string NotComplete, string Stopped, string NotRun);

    private static readonly Dictionary<string, Words> Table = new(StringComparer.OrdinalIgnoreCase)
    {
        [FinalCommentLanguages.English] = new("What was done:", "Pull request:", "Commit:", "Changed files:", "How to check:", "Not complete, review findings still open:", "The review stopped:", "Not complete: the review did not run"),
        [FinalCommentLanguages.Polish] = new("Co zrobiono:", "Pull request:", "Commit:", "Zmienione pliki:", "Jak sprawdzić:", "Nie zakończone, otwarte uwagi z przeglądu:", "Przegląd zatrzymał się:", "Nie zakończone: przegląd się nie odbył"),
        [FinalCommentLanguages.Ukrainian] = new("Що зроблено:", "Pull request:", "Коміт:", "Змінені файли:", "Як перевірити:", "Не завершено, відкриті зауваження рев'ю:", "Рев'ю зупинилося:", "Не завершено: рев'ю не відбулося"),
        [FinalCommentLanguages.Russian] = new("Что сделано:", "Pull request:", "Коммит:", "Изменённые файлы:", "Как проверить:", "Не завершено, открытые замечания ревью:", "Ревью остановилось:", "Не завершено: ревью не выполнялось"),
    };

    /// <summary>True when the signature adds the line <see cref="AutopilotSignature"/>; any other value (also an unknown one) leaves the tool out.</summary>
    public static bool Signs(string? signature) =>
        string.Equals(signature, FinalCommentSignatures.Autopilot, StringComparison.OrdinalIgnoreCase);

    /// <summary>The comment for a <c>released</c> event. A part the event does not have is left out; a language that is not known falls back to English.</summary>
    public static string Build(TaskEvent evt, string title, string? language, string? signature)
    {
        ArgumentNullException.ThrowIfNull(evt);
        var words = language is not null && Table.TryGetValue(language.Trim(), out var found) ? found : Table[FinalCommentLanguages.English];
        var parts = new List<string>();
        if (Clean(evt.Summary, MaxSummaryChars) is { } summary)
        {
            parts.Add(words.Done);
            parts.Add(summary);
        }
        else if (!string.IsNullOrWhiteSpace(title))
        {
            parts.Add(words.Done);
            parts.Add(Clean(title, MaxLineChars) ?? title);
        }

        // A review loop that stopped without an approval is never reported as done: the open findings come first.
        var remaining = (evt.Remaining ?? []).Select(r => Clean(r, MaxLineChars)).OfType<string>().Take(MaxFiles).ToList();
        if (remaining.Count > 0)
        {
            parts.Insert(0, words.NotComplete);
            parts.InsertRange(1, remaining);
            if (Clean(evt.StopReason, MaxLineChars) is { } stopReason)
            {
                parts.Insert(1 + remaining.Count, $"{words.Stopped} {stopReason}");
            }
        }

        if (evt.ReviewNotRun == true)
        {
            var why = Clean(evt.StopReason, MaxLineChars);
            parts.Insert(0, why is null ? words.NotRun : $"{words.NotRun} ({why})");
        }

        if ((evt.PullRequest ?? evt.MergedPullRequest) is { Length: > 0 } pullRequest)
        {
            parts.Add($"{words.PullRequest} {pullRequest}");
        }

        if (!string.IsNullOrWhiteSpace(evt.Commit))
        {
            var branch = string.IsNullOrWhiteSpace(evt.BaseBranch) ? string.Empty : $" ({evt.BaseBranch.Trim()})";
            parts.Add($"{words.Commit} {Short(evt.Commit)}{branch}");
        }

        var files = (evt.Files ?? []).Select(f => Clean(f, MaxLineChars)).OfType<string>().ToList();
        if (files.Count > 0)
        {
            parts.Add(words.Files);
            parts.AddRange(files.Take(MaxFiles));
            if (files.Count > MaxFiles)
            {
                parts.Add($"(+{files.Count - MaxFiles})");
            }
        }

        var testing = (evt.Testing ?? []).Select(t => Clean(t, MaxLineChars)).OfType<string>().Take(MaxTestingItems).ToList();
        if (testing.Count > 0)
        {
            parts.Add(words.Check);
            parts.AddRange(testing);
        }

        if (Signs(signature))
        {
            parts.Add(AutopilotSignature);
        }

        return string.Join("\n\n", parts);
    }

    private static string? Clean(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var line = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => l.Length > 0));
        return line.Length > max ? line[..max].TrimEnd() + "..." : line;
    }

    private static string Short(string sha) => sha.Length > 9 ? sha[..9] : sha;
}
