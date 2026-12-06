namespace Autopilot.Core.Pool;

/// <summary>
/// Finds out whether triage asks again a question the pool master already answered for the same task (ADR 0059).
/// Code only. The match is simple on purpose: the same words, mostly. An un-park by the master clears the answer
/// counter, so the stored answer decisions are the memory.
/// </summary>
public static class TriageRepeat
{
    /// <summary>Share of the words two questions must have in common to count as the same question.</summary>
    private const double Same = 0.5;

    private const int MinWordLength = 4;

    /// <summary>How many earlier answers of the master (not undone) were for a question like <paramref name="question"/>; 0 when none.</summary>
    public static int Answered(string workItemId, string question, IEnumerable<PoolDecision> decisions)
    {
        ArgumentNullException.ThrowIfNull(decisions);
        var now = Words(question);
        return now.Count == 0
            ? 0
            : decisions.Count(d => d.WorkItemId == workItemId && d.Kind == DecisionKinds.Answer && d.RevertedAt is null
                && !d.SelfAnsweredForHuman && d.Question != ParkedEndings.EndingQuestion && Overlap(now, Words(d.Question)) >= Same);
    }

    private static double Overlap(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0)
        {
            return 0;
        }

        var shared = a.Count(b.Contains);
        return (double)shared / Math.Min(a.Count, b.Count);
    }

    private static HashSet<string> Words(string text) =>
        [.. text.Split([' ', '\t', '\r', '\n', '.', ',', ';', ':', '?', '!', '(', ')', '"', '\'', '`', '/', '-', '—'], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= MinWordLength)
            .Select(w => w.ToLowerInvariant())];
}
