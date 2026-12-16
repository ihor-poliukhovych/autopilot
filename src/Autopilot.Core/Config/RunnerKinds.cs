namespace Autopilot.Core.Config;

/// <summary>
/// The runners an agent run can use (ADR 0195): the Claude subscription (default), an Anthropic API key from an environment
/// variable, or Amazon Bedrock or Google Vertex through their usual environment settings. A key is never stored in settings.
/// </summary>
public static class RunnerKinds
{
    public const string Subscription = "subscription";
    public const string Api = "api";
    public const string Bedrock = "bedrock";
    public const string Vertex = "vertex";

    /// <summary>The variable the key is read from when <c>apiKeyVariable</c> is not set.</summary>
    public const string DefaultKeyVariable = "ANTHROPIC_API_KEY";

    public static IReadOnlyList<string> All { get; } = [Subscription, Api, Bedrock, Vertex];

    public static bool IsValid(string? runner) => runner is not null && All.Contains(runner, StringComparer.Ordinal);

    /// <summary>The runner of a role: its own <c>runner</c>, else the project's, else the subscription.</summary>
    public static string Resolve(AutopilotConfig config, RoleConfig? role)
    {
        ArgumentNullException.ThrowIfNull(config);
        var name = (role?.Runner ?? config.Runner)?.Trim().ToLowerInvariant();
        return IsValid(name) ? name! : Subscription;
    }

    /// <summary>The name of the environment variable that holds the API key of the project.</summary>
    public static string KeyVariable(AutopilotConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return string.IsNullOrWhiteSpace(config.ApiKeyVariable) ? DefaultKeyVariable : config.ApiKeyVariable.Trim();
    }

    /// <summary>True when the variable name may be used as a key variable: letters, digits and underscores, not starting with a digit.</summary>
    public static bool IsValidVariableName(string name) =>
        name.Length > 0 && !char.IsDigit(name[0]) && name.All(c => c == '_' || char.IsAsciiLetterOrDigit(c));

    /// <summary>
    /// The sentence that says why a runner cannot start, or null when it can. Only an <c>api</c> runner needs a variable:
    /// Bedrock and Vertex read the usual settings of their own tools. The value is never part of the sentence.
    /// </summary>
    public static string? MissingKeyProblem(string runner, string keyVariable, Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        if (!string.Equals(runner, Api, StringComparison.Ordinal))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(getEnvironmentVariable(keyVariable))
            ? $"the runner is \"api\" but the environment variable {keyVariable} is not set. Set it in the environment Autopilot runs in; the key is never stored in settings."
            : null;
    }
}
