using System.Text.Json;

namespace Autopilot.Core.Policy;

/// <summary>
/// A cap on how often one shell command may run in a single agent run (ADR 0056): a scheduled run may add at most a few
/// tasks. The evaluator is stateless, so the hook counts here, in a file next to the tool-call counter.
/// </summary>
public static class CommandLimits
{
    /// <summary>Command lines with a cap (the allowed prefix, project and label included) and the cap itself.</summary>
    public static IReadOnlyDictionary<string, int> For(string projectKey, int maxTaskAdds) =>
        new Dictionary<string, int>(StringComparer.Ordinal) { [$"autopilot task add --project {projectKey} --label process-improvement"] = maxTaskAdds };

    /// <summary>
    /// Counts an allowed call that is a capped command and returns the reason to deny it when it is over its cap, else null.
    /// Other calls are not counted.
    /// </summary>
    public static string? Check(ToolCall call, ToolPolicy policy)
    {
        if (policy.CommandLimits is not { Count: > 0 } limits || !string.Equals(call.ToolName, "Bash", StringComparison.Ordinal)
            || call.ToolInput.ValueKind != JsonValueKind.Object
            || !call.ToolInput.TryGetProperty("command", out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var command = value.GetString()!.Trim();
        var index = 0;
        foreach (var (prefix, max) in limits)
        {
            index++;
            if (!command.Equals(prefix, StringComparison.Ordinal) && !command.StartsWith(prefix + " ", StringComparison.Ordinal))
            {
                continue;
            }

            var file = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(policy.CounterFile))!, $"command-limit-{index}.count");
            var used = ToolCallCounter.Increment(file);
            return used > max
                ? $"at most {max} calls of '{prefix}' are allowed in one run, and {max} were made already. Give your final answer now."
                : null;
        }

        return null;
    }
}
