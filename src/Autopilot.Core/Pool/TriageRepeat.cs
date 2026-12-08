namespace Autopilot.Core.Pool;

/// <summary>
/// Finds out whether triage asks again a question the pool master already answered for the same task (ADR 0062).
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

    /// <summary>A new question that repeats an earlier decision: the decision and the 1-based number of the new option that means the chosen one.</summary>
    public sealed record Carry(PoolDecision Decision, int Option);

    /// <summary>Share of the words (Dice) a new option must share with the chosen one to be the same choice.</summary>
    private const double SameOption = 0.7;

    /// <summary>How much better than every other option the best one must be, so a near tie is not guessed.</summary>
    private const double Margin = 0.2;

    /// <summary>
    /// The earlier decision of the same task, not undone (self-answered ones included), whose question is like the new one
    /// and whose chosen option clearly matches exactly one of the new options by its words, however they are worded or
    /// ordered. Newest decision first. Null when nothing matches clearly: the question is asked as before, never guessed.
    /// A carried-over decision counts only while the decision it came from is not undone.
    /// </summary>
    public static Carry? Match(string workItemId, string question, IReadOnlyList<string> options, IEnumerable<PoolDecision> decisions)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(decisions);
        var now = Words(question);
        var all = decisions.ToList();
        if (now.Count == 0 || options.Count == 0)
        {
            return null;
        }

        foreach (var d in all.Where(d => d.WorkItemId == workItemId && d.Kind == DecisionKinds.Answer && d.RevertedAt is null
                     && !string.IsNullOrWhiteSpace(d.ChosenOption) && d.Question != ParkedEndings.EndingQuestion).OrderByDescending(d => d.Id))
        {
            if (d.CarriedFrom is { } origin && all.Any(o => o.Id == origin && o.RevertedAt is not null))
            {
                continue;
            }

            if (Overlap(now, Words(d.Question)) < Same)
            {
                continue;
            }

            var chosen = OptionWords(d.ChosenOption!);
            var scores = options.Select(o => Dice(chosen, OptionWords(o))).ToList();
            var best = scores.Max();
            if (best >= SameOption && scores.Count(s => s > best - Margin) == 1)
            {
                return new Carry(d, scores.IndexOf(best) + 1);
            }
        }

        return null;
    }

    private static double Dice(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0)
        {
            return 0;
        }

        return 2.0 * a.Count(b.Contains) / (a.Count + b.Count);
    }

    private static HashSet<string> OptionWords(string text) => Words(text, 3);

    private static double Overlap(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0)
        {
            return 0;
        }

        var shared = a.Count(b.Contains);
        return (double)shared / Math.Min(a.Count, b.Count);
    }

    private static HashSet<string> Words(string text, int minLength = MinWordLength) =>
        [.. text.Split([' ', '\t', '\r', '\n', '.', ',', ';', ':', '?', '!', '(', ')', '"', '\'', '`', '/', '-', '—'], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= minLength)
            .Select(w => w.ToLowerInvariant())];
}
