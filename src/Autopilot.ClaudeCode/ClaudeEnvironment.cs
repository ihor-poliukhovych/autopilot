using Autopilot.Core;
using Autopilot.Core.Process;

namespace Autopilot.ClaudeCode;

/// <summary>Prepares the child process environment so the run uses the subscription login and sees no secrets.</summary>
public static class ClaudeEnvironment
{
    /// <summary>Variables that would switch Claude Code from the subscription login to API billing.</summary>
    public static IReadOnlyList<string> RemovedVariables { get; } = ["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN"];

    /// <summary>Turns off background shells in Claude Code, also the automatic move at a command's time limit.</summary>
    public const string DisableBackgroundTasksVariable = "CLAUDE_CODE_DISABLE_BACKGROUND_TASKS";

    /// <summary>The variables that move the config folder of Claude Code, and with it the stored sign-in.</summary>
    public static IReadOnlyList<string> ConfigFolderVariables { get; } = ["CLAUDE_CONFIG_DIR", "CLAUDE_SECURESTORAGE_CONFIG_DIR"];

    /// <summary>
    /// What every <c>claude</c> process gets besides the allow-list, so that the account check and the agent runs read
    /// the sign-in the person made: the config folder variables, and the user name (a macOS keychain entry is stored
    /// under an account name). None of them holds a secret. Build and test commands do not get them.
    /// </summary>
    public static IReadOnlyList<string> AccountVariables { get; } = [.. ConfigFolderVariables, "USER", "LOGNAME"];

    /// <summary>
    /// Keeps only the <see cref="ChildEnvironment"/> allow-list, <see cref="AccountVariables"/> and
    /// <paramref name="passEnvironment"/>, in place. ANTHROPIC_* and AUTOPILOT_* are always removed. The hook and
    /// every shell command the agent starts inherit this environment from Claude Code.
    /// </summary>
    public static void Apply(IDictionary<string, string?> environment, IEnumerable<string>? passEnvironment = null) =>
        ChildEnvironment.Apply(environment, [.. AccountVariables, .. passEnvironment ?? []]);

    /// <summary>The environment of an agent run: <see cref="Apply"/>, the run's own variables, and background tasks off.</summary>
    public static void ApplyForRun(IDictionary<string, string?> environment, IEnumerable<string>? passEnvironment = null, AgentEnvironment? extra = null)
    {
        Apply(environment, passEnvironment);
        AddRunEnvironment(environment, extra);

        // Without this, a command that reaches its time limit moves to the background and keeps the run open.
        environment[DisableBackgroundTasksVariable] = "1";
    }

    /// <summary>
    /// Adds a run's own environment after <see cref="Apply"/>: the folder first on PATH and the <c>AUTOPILOT</c> variable.
    /// </summary>
    public static void AddRunEnvironment(IDictionary<string, string?> environment, AgentEnvironment? extra)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (extra is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(extra.PathPrefix))
        {
            var key = environment.Keys.FirstOrDefault(k => k.Equals("PATH", StringComparison.OrdinalIgnoreCase)) ?? "PATH";
            environment[key] = environment.TryGetValue(key, out var path) && !string.IsNullOrEmpty(path)
                ? extra.PathPrefix + Path.PathSeparator + path
                : extra.PathPrefix;
        }

        if (!string.IsNullOrWhiteSpace(extra.AutopilotPath))
        {
            environment["AUTOPILOT"] = extra.AutopilotPath;
        }

        if (!string.IsNullOrWhiteSpace(extra.WorkspaceRoot))
        {
            environment["AUTOPILOT_WORKSPACE"] = extra.WorkspaceRoot;
        }
    }
}
