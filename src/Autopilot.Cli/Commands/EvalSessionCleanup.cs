using System.Collections.Concurrent;
using Autopilot.ClaudeCode;
using Autopilot.Core;

namespace Autopilot.Cli.Commands;

/// <summary>
/// Remembers the session ids the pipeline gives to the agent runs of an eval (a run without a workspace records no
/// session), so that <see cref="DeleteAll"/> can delete them when the eval ends (ADR 0287). Only ids seen here are deleted.
/// </summary>
internal sealed class EvalSessionCleanup(IAgentRunner inner) : IAgentRunner
{
    private readonly ConcurrentDictionary<string, bool> _ids = new(StringComparer.Ordinal);

    public AgentCapabilities Capabilities => inner.Capabilities;

    public void SweepSessions() => inner.SweepSessions();

    public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            _ids[request.SessionId] = true;
        }

        return inner.RunAsync(request, ct);
    }

    /// <summary>Deletes the remembered sessions in <paramref name="configFolder"/>. Never throws for a file problem.</summary>
    public void DeleteAll(string configFolder, Action<string>? log = null)
    {
        foreach (string id in _ids.Keys)
        {
            ClaudeSessionCleanup.Delete(configFolder, id, log);
        }
    }

    /// <summary>The Claude config folder a run without a sign-in uses.</summary>
    public static string ConfigFolder(CliContext context) =>
        context.ClaudeConfigFolder is { Length: > 0 } given ? given
        : Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } moved ? Path.GetFullPath(moved)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
}
