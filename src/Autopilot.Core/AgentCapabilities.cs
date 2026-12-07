namespace Autopilot.Core;

/// <summary>
/// What an agent runner can really do. A runner lists only what it enforces or delivers itself; a caller that needs one
/// of these checks the flag instead of assuming it (see <see cref="IAgentRunner.Capabilities"/>).
/// </summary>
[Flags]
public enum AgentCapabilities
{
    /// <summary>Nothing declared: the runner only answers a run with one result.</summary>
    None = 0,

    /// <summary>The runner reports the agent's progress while the run is still going, not only at its end.</summary>
    Streaming = 1,

    /// <summary>A stored conversation of <see cref="AgentRunRequest.SessionId"/> can be continued with <see cref="AgentRunRequest.ResumeSession"/>.</summary>
    Resume = 2,

    /// <summary>The result carries the agent's real token counts in <see cref="AgentRunResult.Usage"/>.</summary>
    ReportsTokens = 4,

    /// <summary>The runner itself stops the agent from using a tool that is not in the role's allowed tools.</summary>
    EnforcesToolAllowList = 8,

    /// <summary>The runner can run an agent that cannot change any file (a request with no writable paths).</summary>
    ReadOnlyRun = 16,
}
