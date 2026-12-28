using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Process;

namespace Autopilot.ClaudeCode;

/// <summary>Prepares the child process environment so the run uses the subscription login and sees no secrets.</summary>
public static class ClaudeEnvironment
{
    /// <summary>Variables that would switch Claude Code from the subscription login to API billing.</summary>
    public static IReadOnlyList<string> RemovedVariables { get; } = ["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN"];

    /// <summary>Turns off background shells in Claude Code, also the automatic move at a command's time limit.</summary>
    public const string DisableBackgroundTasksVariable = "CLAUDE_CODE_DISABLE_BACKGROUND_TASKS";

    /// <summary>Turns off Claude Code's auto-memory (a person's private notes) for a run, by the process environment only.</summary>
    public const string DisableAutoMemoryVariable = "CLAUDE_CODE_DISABLE_AUTO_MEMORY";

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

        // A person's auto-memory is neither loaded nor written by a run (ADR 0300). Set last, so no value from the
        // own environment, passEnvironment or the run's extras can turn it back on. Nothing in the config folder changes.
        environment[DisableAutoMemoryVariable] = "1";

        // A build the agent starts must not hand projects to a foreign MSBuild node that cannot see the worktree (#878).
        environment["MSBUILDDISABLENODEREUSE"] = "1";
        environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
    }

    /// <summary>The key variable the claude process of an api run reads. Set on that one process only (ADR 0195).</summary>
    public const string ApiKeyTarget = "ANTHROPIC_API_KEY";

    /// <summary>What a Bedrock run copies from Autopilot's own environment into its claude process, besides the switch itself.</summary>
    public static IReadOnlyList<string> BedrockVariables { get; } =
    [
        "AWS_REGION", "AWS_DEFAULT_REGION", "AWS_PROFILE", "AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY", "AWS_SESSION_TOKEN",
        "AWS_BEARER_TOKEN_BEDROCK", "AWS_SHARED_CREDENTIALS_FILE", "AWS_CONFIG_FILE",
    ];

    /// <summary>What a Vertex run copies from Autopilot's own environment into its claude process, besides the switch itself.</summary>
    public static IReadOnlyList<string> VertexVariables { get; } =
    [
        "ANTHROPIC_VERTEX_PROJECT_ID", "CLOUD_ML_REGION", "GOOGLE_CLOUD_PROJECT", "GOOGLE_APPLICATION_CREDENTIALS",
    ];

    /// <summary>
    /// Adds what the runner of a run needs to the environment of its <c>claude</c> process, after <see cref="ApplyForRun"/>:
    /// the key of an api runner, or the provider switch and settings of Bedrock or Vertex. Returns why the run cannot start
    /// (never the value), or null. The subscription runner adds nothing, so ANTHROPIC_* stays removed. Build, test and gate
    /// commands never go through here, so they never get these variables (ADR 0195).
    /// </summary>
    public static string? ApplyRunner(IDictionary<string, string?> environment, string? runner, string? keyVariable, Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        switch (runner)
        {
            case null or "" or RunnerKinds.Subscription:
                return null;
            case RunnerKinds.Api:
                var variable = string.IsNullOrWhiteSpace(keyVariable) ? RunnerKinds.DefaultKeyVariable : keyVariable;
                if (RunnerKinds.MissingKeyProblem(runner, variable, getEnvironmentVariable) is { } problem)
                {
                    return problem;
                }

                environment[ApiKeyTarget] = getEnvironmentVariable(variable);
                return null;
            case RunnerKinds.Bedrock:
                environment["CLAUDE_CODE_USE_BEDROCK"] = "1";
                Copy(environment, BedrockVariables, getEnvironmentVariable);
                return null;
            case RunnerKinds.Vertex:
                environment["CLAUDE_CODE_USE_VERTEX"] = "1";
                Copy(environment, VertexVariables, getEnvironmentVariable);
                return null;
            default:
                return $"the runner \"{runner}\" is not known. Use one of: {string.Join(", ", RunnerKinds.All)}.";
        }
    }

    private static void Copy(IDictionary<string, string?> environment, IEnumerable<string> names, Func<string, string?> get)
    {
        foreach (var name in names)
        {
            if (get(name) is { Length: > 0 } value)
            {
                environment[name] = value;
            }
        }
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
