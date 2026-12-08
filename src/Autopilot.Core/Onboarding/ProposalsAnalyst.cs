using Autopilot.Core.Onboarding.Prompts;

namespace Autopilot.Core.Onboarding;

/// <summary>What a read-only agent returns for one prompt.</summary>
public sealed record AnalystAgentReply(string Output, int StepsUsed, int TokensUsed);

/// <summary>Runs one read-only agent turn with the given prompt.</summary>
public interface IAnalystAgent
{
    Task<AnalystAgentReply> RunAsync(string prompt, AnalystLimits limits, CancellationToken cancellationToken = default);
}

/// <summary>
/// The onboarding analyst backed by an agent: reads a bounded repository sample, builds the analyst prompt,
/// and parses the agent's answer into proposals. Malformed output throws <see cref="ProposalParseException"/>.
/// </summary>
public sealed class ProposalsAnalyst(IAnalystAgent agent, string repositoryRoot, RepositorySampleLimits? sampleLimits = null) : IOnboardingAnalyst
{
    public async Task<AnalystResult> AnalyzeAsync(OnboardingFacts facts, AnalystLimits limits, CancellationToken cancellationToken = default)
    {
        var sample = RepositorySampleReader.Read(repositoryRoot, sampleLimits);
        var prompt = AnalystPrompt.Build(facts, sample, Prompts.RepositoryRuleFiles.Read(repositoryRoot));
        var reply = await agent.RunAsync(prompt, limits, cancellationToken);
        var proposals = ProposalsParser.Parse(reply.Output, reply.StepsUsed, reply.TokensUsed);
        return new AnalystResult(proposals, reply.StepsUsed, reply.TokensUsed);
    }
}
