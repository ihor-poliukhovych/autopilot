using Autopilot.Core.Knowledge;

namespace Autopilot.Core.Onboarding;

/// <summary>The project budget as the onboarding run sees it.</summary>
public interface IOnboardingBudget
{
    /// <summary>Consumes one agent run; false when none is left.</summary>
    bool TryConsumeRun();

    void RecordUsage(int steps, int tokens);
}

public enum OnboardingRunOutcome
{
    Completed,
    SkippedBudget,
    StoppedByStepLimit,
    StoppedByTokenLimit,
}

public sealed record OnboardingRunResult(OnboardingRunOutcome Outcome, int Added, int Dropped, int StepsUsed, int TokensUsed);

/// <summary>Asks the analyst for proposals and stores them as pending knowledge base proposals. Never applies them.</summary>
public sealed class OnboardingAnalysisRun(IOnboardingAnalyst analyst, KbProposalStore store, IOnboardingBudget budget, AnalystLimits limits)
{
    public const string SourcePrefix = "onboarding:";

    public async Task<OnboardingRunResult> RunAsync(OnboardingFacts facts, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (!budget.TryConsumeRun())
        {
            return new OnboardingRunResult(OnboardingRunOutcome.SkippedBudget, 0, 0, 0, 0);
        }

        var result = await analyst.AnalyzeAsync(facts, limits, cancellationToken);
        budget.RecordUsage(result.StepsUsed, result.TokensUsed);

        var outcome = result.StepsUsed > limits.MaxSteps ? OnboardingRunOutcome.StoppedByStepLimit
            : result.TokensUsed > limits.MaxTokens ? OnboardingRunOutcome.StoppedByTokenLimit
            : OnboardingRunOutcome.Completed;

        int added = 0, dropped = 0;
        foreach (var produced in result.Proposals)
        {
            if (produced.Step > limits.MaxSteps || produced.TokensAtProduction > limits.MaxTokens)
            {
                continue;
            }

            if (store.Add(WithEvidence(produced)) is null)
            {
                dropped++;
            }
            else
            {
                added++;
            }
        }

        return new OnboardingRunResult(outcome, added, dropped, result.StepsUsed, result.TokensUsed);
    }

    private static KbProposal WithEvidence(AnalystProposal produced)
    {
        var p = produced.Proposal;
        var sources = p.SourceTaskIds
            .Select(s => s.StartsWith(SourcePrefix, StringComparison.Ordinal) ? s : SourcePrefix + s)
            .Concat(produced.Files.Select(f => $"{SourcePrefix}file:{f}"))
            .Concat(produced.Facts.Select(f => $"{SourcePrefix}fact:{f}"))
            .Concat((produced.Conflicts ?? []).Select(c => $"{SourcePrefix}conflict:{c}"));
        var basis = $"Based on files: {string.Join(", ", produced.Files)}; facts: {string.Join(", ", produced.Facts)}.";
        var reason = string.IsNullOrWhiteSpace(p.Reason) ? basis : $"{p.Reason} {basis}";
        return new KbProposal(p.Kind, p.TargetPath, p.Content, sources, reason);
    }
}
