using Autopilot.Core.Analysis;
using Autopilot.Core.Knowledge;

namespace Autopilot.Core.Onboarding;

/// <summary>The facts already detected for a project; the analyst's only input.</summary>
public sealed record OnboardingFacts(
    IReadOnlyList<StyleFact> StyleFacts,
    IReadOnlyDictionary<string, ConventionFinding> Conventions,
    IReadOnlyList<RepoAsset> Assets);

/// <summary>Bounds the run passes to the analyst.</summary>
public sealed record AnalystLimits(int MaxSteps, int MaxTokens);

/// <summary>
/// A proposal with the evidence it rests on and the step and token count at the moment it was produced.
/// </summary>
public sealed record AnalystProposal(
    KbProposal Proposal,
    IReadOnlyList<string> Files,
    IReadOnlyList<string> Facts,
    int Step = 1,
    int TokensAtProduction = 0,
    IReadOnlyList<string>? Conflicts = null);

public sealed record AnalystResult(IReadOnlyList<AnalystProposal> Proposals, int StepsUsed, int TokensUsed);

/// <summary>
/// The read-only onboarding analyst. Implementations expose only read-only tools (read, list, search)
/// and never write to the repository or the knowledge base. They only return proposals; the run stores them.
/// </summary>
public interface IOnboardingAnalyst
{
    Task<AnalystResult> AnalyzeAsync(OnboardingFacts facts, AnalystLimits limits, CancellationToken cancellationToken = default);
}

/// <summary>Scripted analyst for tests.</summary>
public sealed class FakeOnboardingAnalyst(IEnumerable<AnalystProposal> proposals, int stepsUsed, int tokensUsed) : IOnboardingAnalyst
{
    private readonly List<AnalystProposal> _proposals = [.. proposals];

    public int Calls { get; private set; }

    public OnboardingFacts? LastFacts { get; private set; }

    public AnalystLimits? LastLimits { get; private set; }

    public Task<AnalystResult> AnalyzeAsync(OnboardingFacts facts, AnalystLimits limits, CancellationToken cancellationToken = default)
    {
        Calls++;
        LastFacts = facts;
        LastLimits = limits;
        return Task.FromResult(new AnalystResult(_proposals, stepsUsed, tokensUsed));
    }
}
