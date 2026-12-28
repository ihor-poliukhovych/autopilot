using Autopilot.Core.Knowledge;

namespace Autopilot.Core.Roles;

/// <summary>
/// Adds the project skill to the system prompt of every run, so no role has to remember to. The file is read at each run:
/// an edit acts on the next agent. Every runner of a project is wrapped in this (<c>ProjectServices.CreateRunner</c>).
/// </summary>
public sealed class ProjectSkillRunner(IAgentRunner inner, string projectRoot, string? dataFolder = null) : IAgentRunner
{
    public IAgentRunner Inner => inner;

    // The interface default is "none": without this the wrapper would switch off what the real runner can do.
    public AgentCapabilities Capabilities => inner.Capabilities;

    public void SweepSessions() => inner.SweepSessions();

    public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var block = ProjectSkill.Block(ProjectSkill.Read(projectRoot, dataFolder)?.Text);
        if (block.Length == 0)
        {
            return inner.RunAsync(request, ct);
        }

        var system = string.IsNullOrWhiteSpace(request.SystemPrompt) ? block : request.SystemPrompt.TrimEnd() + "\n\n" + block;
        return inner.RunAsync(request with { SystemPrompt = system }, ct);
    }
}
