using Autopilot.Core.Config;
using Autopilot.Core.Policy;

namespace Autopilot.Core.Pipeline;

/// <summary>The one rule for a stored goal check command (D-071), used when a person sets it and again before every run.</summary>
public static class GoalCheckPolicy
{
    /// <summary>
    /// Allowed when the shell policy of the implementer role allows it: a project command exactly as configured, or a command
    /// of the role's allowed list, with no chaining, redirection, substitution, variables, quotes or escapes.
    /// </summary>
    public static PolicyDecision Evaluate(AutopilotConfig config, string command)
    {
        ArgumentNullException.ThrowIfNull(config);
        var allowed = config.Roles.For(AgentRole.Implementer).AllowedCommands
            .Concat(ToolPolicyEvaluator.ReadOnlyGitCommands).Distinct(StringComparer.Ordinal).ToList();
        return ToolPolicyEvaluator.EvaluateShellCommand(command, allowed, AutopilotPipeline.ConfiguredCommands(config));
    }
}
