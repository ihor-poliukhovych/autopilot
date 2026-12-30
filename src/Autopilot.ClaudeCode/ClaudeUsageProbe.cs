using Autopilot.Core.Workspace;

namespace Autopilot.ClaudeCode;

/// <summary>
/// Runs <c>claude -p "/usage"</c> in the config folder of one sign-in (ADR 0331). Claude Code has no machine-readable form of it
/// (2.1.358), so the text is parsed by <see cref="ClaudeUsageParser"/>; the time of the reading comes from <c>.claude.json</c>.
/// </summary>
public static class ClaudeUsageProbes
{
    /// <summary>How long the call may take before it counts as no answer.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>A probe that starts the configured <c>claude</c> program. An executable that cannot be found is an answer that cannot be read.</summary>
    public static ClaudeUsageProbe Create(string configuredExecutable) => async (signIn, ct) =>
    {
        if (ClaudeExecutableResolver.Resolve(configuredExecutable) is not { } executable)
        {
            return new ClaudeUsageAnswer(string.Empty, false, -1);
        }

        var result = await ClaudeAuth.RunClaudeAsync(executable, ["-p", "/usage"], Timeout, ct, signIn.ConfigFolder).ConfigureAwait(false);
        return new ClaudeUsageAnswer(result.StandardOutput, result.TimedOut, result.ExitCode);
    };
}
