using System.Security.Cryptography;
using System.Text;
using Autopilot.Core.Config;
using Autopilot.Core.Prompts;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Sync;

/// <summary>
/// The text a person reads on the tracker item after triage (ADR 0137): how the task was understood, what is planned and how it
/// will be checked. <see cref="Summarize"/> takes the three parts from a triage result, <see cref="Build"/> makes the comment of the
/// <c>triaged</c> event: the rule's own template, or the built-in one in the project's language.
/// </summary>
public static class TriagedComment
{
    /// <summary>The headings of the built-in comment in one language.</summary>
    private sealed record Words(string Understanding, string Plan, string Testing, string Question, TriageDetailText.Headings Detail, string Recommended);

    private static readonly Dictionary<string, Words> Texts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = new("How we understand the task:", "What we plan to do:", "How to test:", "Open question:", TriageDetailText.English, "recommended"),
        ["pl"] = new("Jak rozumiemy zadanie:", "Co planujemy zrobi\u0107:", "Jak to przetestowa\u0107:", "Otwarte pytanie:",
            new("Szczeg\u00f3\u0142owy opis (triage Autopilota)", "O co chodzi:", "Co pokazuje kod:", "Oczekiwane zachowanie:", "Niejasne punkty:"), "zalecane"),
        ["ru"] = new("\u041a\u0430\u043a \u043c\u044b \u043f\u043e\u043d\u0438\u043c\u0430\u0435\u043c \u0437\u0430\u0434\u0430\u0447\u0443:", "\u0427\u0442\u043e \u043f\u043b\u0430\u043d\u0438\u0440\u0443\u0435\u043c \u0441\u0434\u0435\u043b\u0430\u0442\u044c:", "\u041a\u0430\u043a \u043f\u0440\u043e\u0432\u0435\u0440\u0438\u0442\u044c:", "\u041e\u0442\u043a\u0440\u044b\u0442\u044b\u0439 \u0432\u043e\u043f\u0440\u043e\u0441:",
            new("Подробное описание (триаж Autopilot)", "Что просят:", "Что показывает код:", "Ожидаемое поведение:", "Открытые моменты:"), "рекомендуется"),
        ["uk"] = new("\u042f\u043a \u043c\u0438 \u0440\u043e\u0437\u0443\u043c\u0456\u0454\u043c\u043e \u0437\u0430\u0432\u0434\u0430\u043d\u043d\u044f:", "\u0429\u043e \u043f\u043b\u0430\u043d\u0443\u0454\u043c\u043e \u0437\u0440\u043e\u0431\u0438\u0442\u0438:", "\u042f\u043a \u043f\u0435\u0440\u0435\u0432\u0456\u0440\u0438\u0442\u0438:", "\u0412\u0456\u0434\u043a\u0440\u0438\u0442\u0435 \u043f\u0438\u0442\u0430\u043d\u043d\u044f:",
            new("Докладний опис (triage Autopilot)", "Що просять:", "Що показує код:", "Очікувана поведінка:", "Відкриті моменти:"), "рекомендовано"),
    };

    /// <summary>
    /// The three parts of a triage result for a person. A part the result does not carry is taken from what it has: the reason of an
    /// agent-ready item is how it was understood, the titles of the slice plan are the plan, the acceptance tests (then the
    /// criteria) are how to test.
    /// </summary>
    public static (string? Understanding, IReadOnlyList<string> Plan, IReadOnlyList<string> Testing) Summarize(TriageResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var ready = result.Label == TriageLabel.AgentReady;
        var understanding = !string.IsNullOrWhiteSpace(result.Understanding) ? result.Understanding.Trim()
            : ready && !string.IsNullOrWhiteSpace(result.Reason) ? result.Reason.Trim() : null;
        IReadOnlyList<string> plan = result.Plan is { Count: > 0 } p ? p
            : result.Slices is { Count: > 1 } slices ? [.. slices.Select(s => s.Title)] : [];
        IReadOnlyList<string> testing = result.Testing is { Count: > 0 } t ? t
            : result.AcceptanceTests is { Count: > 0 } tests ? tests : result.AcceptanceCriteria;
        return (understanding, ready ? plan : [], ready ? testing : []);
    }

    /// <summary>A short hash of what a person would read, so a changed result is a new event and the same result is not.</summary>
    public static string ContentHash(TriageResult result)
    {
        var (understanding, plan, testing) = Summarize(result);
        var text = string.Join('\n', understanding, string.Join('\n', plan), string.Join('\n', testing), string.Join('\n', result.AcceptanceCriteria), result.Reason);
        if (result.DetailedDescription is { } detail)
        {
            text += "\n" + TriageDetailText.Render(detail, TriageDetailText.English); // Only when there is one, so older hashes stay.
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }

    /// <summary>True when <c>sync.writeBack.onlyVerdict</c> lets a comment for this verdict through.</summary>
    public static bool Wants(string? onlyVerdict, string? verdict) =>
        string.IsNullOrWhiteSpace(onlyVerdict)
        || string.Equals(onlyVerdict.Trim(), WriteBackVerdicts.Both, StringComparison.OrdinalIgnoreCase)
        || string.Equals(onlyVerdict.Trim(), verdict, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The comment of a <c>triaged</c> event, or null when there is nothing to write. A rule with its own <c>comment</c> is rendered
    /// as it says; a rule that is empty gets the built-in text. The <c>signature</c> line, when set, comes first.
    /// </summary>
    public static string? Build(WriteBackRule rule, SyncWriteBackConfig settings, TaskEvent evt, int taskNumber, string externalId, string title)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(evt);
        string? body;
        if (!string.IsNullOrWhiteSpace(rule.Comment))
        {
            body = WriteBackTemplate.Render(rule.Comment, taskNumber, externalId, title, evt);
        }
        else if (!rule.IsEmpty)
        {
            return null; // A rule that sets only a tag or a state writes only that.
        }
        else
        {
            body = BuiltIn(evt, settings.Language);
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        var signature = settings.Signature?.Trim();
        return string.IsNullOrEmpty(signature) || string.Equals(signature, "none", StringComparison.OrdinalIgnoreCase)
            ? body
            : signature + "\n" + body;
    }

    /// <summary>The question; with two or more options it is the question text and one numbered line per option, the recommended one marked.</summary>
    private static string? QuestionText(TaskEvent evt, Words words)
    {
        if (evt.Options is not { Count: >= 2 } options)
        {
            return evt.Reason;
        }

        var question = TriageQuestion.Resolve(evt.Reason ?? string.Empty, options, evt.Recommended);
        var lines = options.Select((o, i) => $"{i + 1}. {o.ReplaceLineEndings(" ").Trim()}" + (question.Recommended == i ? $" ({words.Recommended})" : string.Empty));
        return question.Text + "\n" + string.Join('\n', lines);
    }

    private static string? BuiltIn(TaskEvent evt, string? language)
    {
        var words = language is not null && Texts.TryGetValue(language.Trim(), out var found) ? found : Texts[WriteBackLanguages.English];
        var sections = new List<string>();
        void Section(string heading, string? text)
        {
            if (!string.IsNullOrWhiteSpace(text))
            {
                sections.Add(heading + "\n" + text);
            }
        }

        Section(words.Understanding, evt.Understanding);
        if (string.Equals(evt.Verdict, WriteBackVerdicts.NeedsHuman, StringComparison.OrdinalIgnoreCase))
        {
            Section(words.Question, QuestionText(evt, words));
        }
        else
        {
            Section(words.Plan, WriteBackTemplate.Lines(evt.Plan));
            Section(words.Testing, WriteBackTemplate.Lines(evt.Testing));
        }

        if (evt.DetailedDescription is { } detail)
        {
            Section(words.Detail.Title, TriageDetailText.Render(detail, words.Detail));
        }

        return sections.Count == 0 ? null : string.Join("\n\n", sections);
    }
}
