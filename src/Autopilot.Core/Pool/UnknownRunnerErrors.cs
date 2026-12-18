namespace Autopilot.Core.Pool;

/// <summary>
/// ADR 0209: an agent failure of kind Other that no infrastructure rule recognises still fails the attempt. When the same
/// text fails two different tasks within an hour, it is probably the runner and not the tasks, so the pool pauses and the
/// Inbox quotes the text. Subtypes the task itself causes never count.
/// </summary>
public sealed class UnknownRunnerErrors
{
    public static readonly TimeSpan Window = TimeSpan.FromHours(1);

    /// <summary>Result subtypes of Claude Code that a task causes itself (too many turns, too much spent, no valid answer).</summary>
    public static readonly IReadOnlyList<string> TaskCausedSubtypes = ["error_max_turns", "error_max_budget_usd", "error_max_structured_output_retries"];

    private readonly object _lock = new();
    private readonly Dictionary<string, Dictionary<string, DateTimeOffset>> _seen = new(StringComparer.Ordinal);

    /// <summary>True when the failure text names a subtype the task causes.</summary>
    public static bool IsTaskCaused(string? message) =>
        !string.IsNullOrEmpty(message) && TaskCausedSubtypes.Any(s => message.Contains($"({s}", StringComparison.Ordinal));

    /// <summary>
    /// Notes a failure of <paramref name="taskId"/> and says whether another task failed with the same text in the last hour.
    /// When it did, the text is forgotten so the pause is recorded once.
    /// </summary>
    public bool Record(string taskId, string? message, DateTimeOffset now, out string text)
    {
        text = AgentFailure.FirstUsefulLine(message);
        if (IsTaskCaused(message))
        {
            return false;
        }

        var key = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
        lock (_lock)
        {
            foreach (var old in _seen.Where(p => p.Value.Values.All(t => now - t > Window)).Select(p => p.Key).ToList())
            {
                _seen.Remove(old);
            }

            if (!_seen.TryGetValue(key, out var tasks))
            {
                _seen[key] = tasks = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            }

            tasks[taskId] = now;
            if (tasks.Any(p => p.Key != taskId && now - p.Value <= Window))
            {
                _seen.Remove(key);
                return true;
            }

            return false;
        }
    }
}
