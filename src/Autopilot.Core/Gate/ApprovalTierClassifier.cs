using Autopilot.Core.Config;
using Autopilot.Core.Paths;

namespace Autopilot.Core.Gate;

/// <summary>The tier of a change and who must approve it. Advice only: it blocks, approves and merges nothing.</summary>
public sealed record ApprovalTierResult(
    string Tier,
    int RequiredPeople,
    IReadOnlyList<string> RequiredGroups,
    bool BotMayApprove,
    int EscalateOnFindings,
    IReadOnlyDictionary<string, string> TierByPath)
{
    /// <summary>People needed given whether the automated review has open findings.</summary>
    public int PeopleFor(bool openFindings) => RequiredPeople + (openFindings ? EscalateOnFindings : 0);
}

/// <summary>
/// Pure classifier: changed paths to a tier. The list is ordered most sensitive first; the first rule that
/// matches a file decides that file, and the highest tier among all files wins. A declared risk can only
/// raise the tier through a rule that names it, never lower it.
/// </summary>
public static class ApprovalTierClassifier
{
    public static IReadOnlyList<ApprovalTierRule> Rules(AutopilotConfig? config)
    {
        var tiers = config?.Approval?.Tiers;
        return tiers is { Count: > 0 } ? tiers : ApprovalTierRule.Defaults;
    }

    public static ApprovalTierResult Classify(
        IEnumerable<string> changedPaths,
        AutopilotConfig? config = null,
        IEnumerable<string>? labels = null,
        RiskLevel? risk = null,
        IEnumerable<string>? commentOnlyPaths = null)
    {
        ArgumentNullException.ThrowIfNull(changedPaths);
        var rules = Rules(config);
        var labelSet = new HashSet<string>(labels ?? [], StringComparer.OrdinalIgnoreCase);
        var commentOnly = new HashSet<string>((commentOnlyPaths ?? []).Select(GlobMatcher.Normalize), StringComparer.OrdinalIgnoreCase);

        var byPath = new Dictionary<string, string>(StringComparer.Ordinal);
        var best = -1; // index in rules; a lower index is a more sensitive tier
        var any = false;
        foreach (var raw in changedPaths)
        {
            var path = GlobMatcher.Normalize(raw);
            if (path.Length == 0)
            {
                continue;
            }

            any = true;
            var index = RuleIndexFor(path, rules, commentOnly);
            byPath[path] = rules[index].Name;
            best = Higher(rules, best, index);
        }

        // Labels and the computed risk level can raise the tier too (any matching rule, most sensitive wins).
        for (var i = 0; i < rules.Count; i++)
        {
            var r = rules[i];
            var byLabel = r.Labels.Any(labelSet.Contains);
            var byRisk = risk is { } level && r.Risks.Contains(level);
            if (byLabel || byRisk)
            {
                best = Higher(rules, best, i);
            }
        }

        if (!any && best < 0)
        {
            // Nothing changed: the lowest tier, which asks for the least.
            best = Enumerable.Range(0, rules.Count).MinBy(i => RankOf(rules, i));
        }

        var rule = rules[best];
        return new ApprovalTierResult(rule.Name, rule.RequiredPeople, rule.RequiredGroups, rule.BotMayApprove, rule.EscalateOnFindings, byPath);
    }

    private static int RankOf(IReadOnlyList<ApprovalTierRule> rules, int index) => rules[index].Rank ?? (rules.Count - 1 - index);

    private static int Higher(IReadOnlyList<ApprovalTierRule> rules, int current, int candidate)
    {
        if (current < 0)
        {
            return candidate;
        }

        var a = RankOf(rules, current);
        var b = RankOf(rules, candidate);
        return b > a || (b == a && candidate < current) ? candidate : current;
    }

    private static int RuleIndexFor(string path, IReadOnlyList<ApprovalTierRule> rules, HashSet<string> commentOnly)
    {
        // A comments-only change is the lowest tier named docs, whatever the file is.
        if (commentOnly.Contains(path))
        {
            var docs = IndexOfName(rules, ApprovalTierRule.Docs);
            if (docs >= 0)
            {
                return docs;
            }
        }

        for (var i = 0; i < rules.Count; i++)
        {
            if (rules[i].Paths.Count > 0 && GlobMatcher.IsMatch(path, rules[i].Paths))
            {
                return i;
            }
        }

        // No rule matched: the code tier, else the last rule.
        var code = IndexOfName(rules, ApprovalTierRule.Code);
        return code >= 0 ? code : rules.Count - 1;
    }

    private static int IndexOfName(IReadOnlyList<ApprovalTierRule> rules, string name)
    {
        for (var i = 0; i < rules.Count; i++)
        {
            if (string.Equals(rules[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }
}
