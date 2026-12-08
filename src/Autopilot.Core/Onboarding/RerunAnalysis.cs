using Autopilot.Core.Knowledge;

namespace Autopilot.Core.Onboarding;

/// <summary>What a re-run of the onboarding analysis stored. Dropped counts differing proposals the store refused (rejected before).</summary>
public sealed record OnboardingRerunResult(
    OnboardingRunOutcome Outcome,
    int New,
    int Changed,
    int Unchanged,
    int Dropped,
    int StepsUsed,
    int TokensUsed);

/// <summary>
/// Re-runs the onboarding analyst and stores only the proposals that differ from the accepted and pending
/// proposals of the project: a target path not seen before (new) or a known target path with different
/// content (changed). Proposals equal in kind, target path and content are skipped. Never applies proposals to files.
/// </summary>
public sealed class OnboardingRerun(IOnboardingAnalyst analyst, KbProposalStore store, IOnboardingBudget budget, AnalystLimits limits)
{
    public async Task<OnboardingRerunResult> RunAsync(OnboardingFacts facts, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (!budget.TryConsumeRun())
        {
            return new OnboardingRerunResult(OnboardingRunOutcome.SkippedBudget, 0, 0, 0, 0, 0, 0);
        }

        var result = await analyst.AnalyzeAsync(facts, limits, cancellationToken);
        budget.RecordUsage(result.StepsUsed, result.TokensUsed);

        var outcome = result.StepsUsed > limits.MaxSteps ? OnboardingRunOutcome.StoppedByStepLimit
            : result.TokensUsed > limits.MaxTokens ? OnboardingRunOutcome.StoppedByTokenLimit
            : OnboardingRunOutcome.Completed;

        var known = store.List()
            .Where(p => p.Status is KbProposalStatus.Accepted or KbProposalStatus.Pending)
            .ToList();
        var fingerprints = known.Select(p => p.Fingerprint).ToHashSet(StringComparer.Ordinal);
        var paths = known.Select(p => NormalizePath(p.TargetPath)).ToHashSet(StringComparer.Ordinal);

        int added = 0, changed = 0, unchanged = 0, dropped = 0;
        foreach (var produced in result.Proposals)
        {
            if (produced.Step > limits.MaxSteps || produced.TokensAtProduction > limits.MaxTokens)
            {
                continue;
            }

            var proposal = produced.Proposal;
            if (fingerprints.Contains(proposal.Fingerprint))
            {
                unchanged++;
                continue;
            }

            var path = NormalizePath(proposal.TargetPath);
            var isChange = paths.Contains(path);
            if (store.Add(WithEvidence(produced)) is null)
            {
                dropped++;
                continue;
            }

            fingerprints.Add(proposal.Fingerprint);
            paths.Add(path);
            if (isChange)
            {
                changed++;
            }
            else
            {
                added++;
            }
        }

        return new OnboardingRerunResult(outcome, added, changed, unchanged, dropped, result.StepsUsed, result.TokensUsed);
    }

    private static string NormalizePath(string path) => path.Trim().Replace('\\', '/').ToLowerInvariant();

    private static KbProposal WithEvidence(AnalystProposal produced)
    {
        const string prefix = OnboardingAnalysisRun.SourcePrefix;
        var p = produced.Proposal;
        var sources = p.SourceTaskIds
            .Select(s => s.StartsWith(prefix, StringComparison.Ordinal) ? s : prefix + s)
            .Concat(produced.Files.Select(f => $"{prefix}file:{f}"))
            .Concat(produced.Facts.Select(f => $"{prefix}fact:{f}"))
            .Concat((produced.Conflicts ?? []).Select(c => $"{prefix}conflict:{c}"));
        var basis = $"Based on files: {string.Join(", ", produced.Files)}; facts: {string.Join(", ", produced.Facts)}.";
        var reason = string.IsNullOrWhiteSpace(p.Reason) ? basis : $"{p.Reason} {basis}";
        return new KbProposal(p.Kind, p.TargetPath, p.Content, sources, reason);
    }
}
