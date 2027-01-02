using Autopilot.Core.Gate;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// The hold for a change to a needs-person path (ADR 0252, ADR 0258). The gate reports <c>paths.needs-person</c> as a
/// finding; the pipeline takes it out of the decision so it is never a failure to fix, and publishes the change as a
/// draft for a person when it was the only finding.
/// </summary>
internal static class NeedsPersonHold
{
    /// <summary>The gate finding for a change to a built-in needs-person path.</summary>
    public const string Rule = "paths.needs-person";

    /// <summary>
    /// ADR 0307: a change of a task about security or authentication is held as a draft for a person and never auto-merged when
    /// a person answered or commented on the task; <paramref name="personSpoke"/> says whether one did, and is asked for such a
    /// task only. It fails closed: when it cannot be read, the change is held too. The warning travels with the passed decision
    /// like the needs-person path hold. Null for any other task. ADR 0345: what the task is about is judged from
    /// <paramref name="sources"/> with its title and label, and the message names what was found; without them the body counts too.
    /// </summary>
    public static GateFinding? AnsweredSecurity(WorkItem item, Func<bool> personSpoke, Pool.SecuritySources? sources = null)
    {
        if (Pool.SecurityTask.Signs(item, sources) is not { } signs)
        {
            return null;
        }

        var about = $"The task is about security or authentication ({signs}) and ";
        try
        {
            return item.Body.Contains(Tasks.TriageAnswer.SectionHeading, StringComparison.Ordinal) || personSpoke()
                ? new GateFinding(PullRequests.AutoMergeRules.AnsweredSecurityRule, about + "was made agent-ready by a person's answer or comment.")
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new GateFinding(PullRequests.AutoMergeRules.AnsweredSecurityRule, about + "whether a person answered or commented on it could not be read.");
        }
    }

    /// <summary>Takes the finding out of the decision. Passed when nothing else was found.</summary>
    public static GateDecision Strip(GateDecision decision, out GateFinding? needsPerson)
    {
        needsPerson = decision.Findings.FirstOrDefault(f => f.RuleId == Rule);
        if (needsPerson is null)
        {
            return decision;
        }

        var rest = decision.Findings.Where(f => f.RuleId != Rule).ToList();
        return new GateDecision(rest.Count == 0 ? GateOutcome.Passed : decision.Outcome, rest)
        {
            Warnings = decision.Warnings,
            Limits = decision.Limits,
        };
    }

    /// <summary>
    /// Appends the end-of-gate notes to the gate log, once after the last round (each round writes the log anew): the
    /// release target warning and, for a passed decision, the needs-person hold, which then travels as a warning in the
    /// gate report. Returns the decision to use.
    /// </summary>
    public static async Task<GateDecision> WriteGateNotesAsync(Action<string> write, string id, string runFolder, string? targetWarning, GateDecision decision, GateFinding? needsPerson, CancellationToken ct)
    {
        var log = Path.Combine(runFolder, "gate-log.txt");
        if (targetWarning is not null)
        {
            write($"{id}: merge gate warning: {targetWarning}");
            await File.AppendAllTextAsync(log, $"{Environment.NewLine}gate warning: {targetWarning}{Environment.NewLine}", ct).ConfigureAwait(false);
        }

        if (needsPerson is null || decision.Outcome != GateOutcome.Passed)
        {
            return decision;
        }

        var note = needsPerson.Message + " A person reviews this change; it is not auto-merged.";
        write($"{id}: merge gate: held as a draft for a person ({needsPerson.Message})");
        await File.AppendAllTextAsync(log, $"{Environment.NewLine}gate hold: {note}{Environment.NewLine}", ct).ConfigureAwait(false);
        return new GateDecision(GateOutcome.Passed, decision.Findings)
        {
            Warnings = [.. decision.Warnings, needsPerson with { Message = note }],
            Limits = decision.Limits,
        };
    }
}
