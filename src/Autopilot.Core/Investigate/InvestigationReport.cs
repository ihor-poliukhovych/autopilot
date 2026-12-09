using System.Text;
using System.Text.Json;
using Autopilot.Core.Prompts;

namespace Autopilot.Core.Investigate;

/// <summary>What happens to a task after its investigation (ADR 0133).</summary>
public enum InvestigationOutcome
{
    /// <summary>A person decides: the report carries a question with options.</summary>
    NeedsHuman,

    /// <summary>No change is needed: the task can be closed.</summary>
    Close,

    /// <summary>The report derived a task for <c>implement</c>.</summary>
    AgentReady,
}

/// <summary>
/// The report of an investigation. <see cref="Answer"/> comes first, then the evidence, the affected scope, the ways to resolve it
/// and a draft reply to the author of the question. The outcome fields hold what the chosen <see cref="Outcome"/> needs.
/// </summary>
public sealed record InvestigationReport(
    string Answer,
    IReadOnlyList<string> Evidence,
    string Scope,
    IReadOnlyList<string> SolutionOptions,
    string DraftReply,
    InvestigationOutcome Outcome,
    string Question,
    IReadOnlyList<string> DecisionOptions,
    int? Recommended,
    string CloseReason,
    string Brief,
    IReadOnlyList<string> AcceptanceCriteria,
    IReadOnlyList<string> WritePaths,
    RiskLevel Risk,
    IReadOnlyList<string> Unavailable)
{
    /// <summary>The report as Markdown, for the task page and a tracker comment.</summary>
    public string ToMarkdown()
    {
        var text = new StringBuilder();
        text.AppendLine("## Answer");
        text.AppendLine();
        text.AppendLine(Answer);
        AppendList(text, "Evidence", Evidence);
        if (!string.IsNullOrWhiteSpace(Scope))
        {
            text.AppendLine();
            text.AppendLine("## Affected scope");
            text.AppendLine();
            text.AppendLine(Scope);
        }

        AppendList(text, "Options", SolutionOptions);
        AppendList(text, "Not checked", Unavailable);
        text.AppendLine();
        text.AppendLine("## Outcome");
        text.AppendLine();
        switch (Outcome)
        {
            case InvestigationOutcome.Close:
                text.AppendLine($"No change is needed. {CloseReason}".TrimEnd());
                break;
            case InvestigationOutcome.AgentReady:
                text.AppendLine("A change is ready for an agent:");
                text.AppendLine();
                text.AppendLine(Brief);
                AppendList(text, "Acceptance criteria", AcceptanceCriteria);
                break;
            default:
                text.AppendLine($"A person decides: {Question}");
                for (var i = 0; i < DecisionOptions.Count; i++)
                {
                    text.AppendLine($"{i + 1}. {DecisionOptions[i]}{(Recommended == i + 1 ? " (recommended)" : string.Empty)}");
                }

                break;
        }

        if (!string.IsNullOrWhiteSpace(DraftReply))
        {
            text.AppendLine();
            text.AppendLine("## Draft reply to the author");
            text.AppendLine();
            text.AppendLine(DraftReply);
        }

        return text.ToString();
    }

    private static void AppendList(StringBuilder text, string heading, IReadOnlyList<string> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        text.AppendLine();
        text.AppendLine($"## {heading}");
        text.AppendLine();
        foreach (var item in items)
        {
            text.AppendLine($"- {item}");
        }
    }

    /// <summary>
    /// Reads the structured answer of the investigation agent. A missing answer, an unknown outcome, or an outcome whose fields are
    /// empty is refused with the reason (an <c>agent-ready</c> without a brief or without acceptance criteria cannot be implemented,
    /// and a <c>needs-human</c> without a question gives the person nothing to decide).
    /// </summary>
    public static bool TryParse(JsonElement? structured, out InvestigationReport? report, out string error)
    {
        report = null;
        if (structured is not { ValueKind: JsonValueKind.Object } json)
        {
            error = "the investigation returned no structured output";
            return false;
        }

        string Str(string name) => json.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? string.Empty).Trim() : string.Empty;
        List<string> List(string name) => json.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => (e.GetString() ?? string.Empty).Trim()).Where(s => s.Length > 0).ToList()
            : [];

        var answer = Str("answer");
        if (answer.Length == 0)
        {
            error = "the investigation gave no answer";
            return false;
        }

        InvestigationOutcome? outcome = Str("outcome").ToLowerInvariant() switch
        {
            "needs-human" or "needs_human" => InvestigationOutcome.NeedsHuman,
            "close" => InvestigationOutcome.Close,
            "agent-ready" or "agent_ready" => InvestigationOutcome.AgentReady,
            _ => null,
        };
        if (outcome is null)
        {
            error = $"the investigation outcome \"{Str("outcome")}\" is not needs-human, close or agent-ready";
            return false;
        }

        var options = List("decisionOptions");
        var recommended = json.TryGetProperty("recommended", out var rec) && rec.ValueKind == JsonValueKind.Number && rec.TryGetInt32(out var n) && n >= 1 && n <= options.Count ? n : (int?)null;
        var risk = Str("risk").ToLowerInvariant() switch { "low" => RiskLevel.Low, "medium" => RiskLevel.Medium, _ => RiskLevel.High };
        var paths = List("writePaths")
            .Select(p => p.Replace('\\', '/').Trim('`', ' ', '/'))
            .Where(p => p.Length > 0 && !p.Split('/').Contains(".."))
            .Take(30)
            .ToList();
        var parsed = new InvestigationReport(answer, List("evidence"), Str("scope"), List("solutionOptions"), Str("draftReply"), outcome.Value,
            Str("question"), options, recommended, Str("closeReason"), Str("brief"), List("acceptanceCriteria"), paths, risk, List("unavailable"));

        // A report that cannot lead anywhere is downgraded to a person's decision, with the reason, instead of lost.
        if (outcome == InvestigationOutcome.AgentReady && (parsed.Brief.Length == 0 || parsed.AcceptanceCriteria.Count == 0))
        {
            parsed = parsed with
            {
                Outcome = InvestigationOutcome.NeedsHuman,
                Question = "The investigation found a change to make but did not write a brief with acceptance criteria. Should an agent implement it, and what must it do?",
                DecisionOptions = ["Write the task from the report and run it", "Leave it, the answer is enough"],
                Recommended = 1,
            };
        }
        else if (outcome == InvestigationOutcome.NeedsHuman && parsed.Question.Length == 0)
        {
            parsed = parsed with { Question = "What should happen after this answer?" };
        }

        report = parsed;
        error = string.Empty;
        return true;
    }
}
