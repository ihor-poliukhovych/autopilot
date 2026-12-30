using System.Text;
using System.Text.Json;
using Autopilot.Core.Policy;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// A run stopped by the role timeout has no answer. This keeps what is known of it in its error text (the last tool calls of
/// the hook log and the diff stat of the worktree) and tells a test loop apart, so the next run gets another prompt.
/// </summary>
public static class TimeoutReport
{
    /// <summary>File in the task's run folder: a run of this task ended in a test loop, so implementer prompts say so.</summary>
    public const string TestLoopFileName = "test-loop.txt";

    /// <summary>A timeout whose last this many shell calls were all the whole test suite is a test loop.</summary>
    public const int TestLoopCalls = 3;

    private const int ShownCalls = 10;
    private const int ShownLines = 20;

    private sealed record Call(string Time, string Tool, bool Allowed, string? Command);

    public static async Task<AgentRunResult> DescribeAsync(
        AgentRunResult result, string runDirectory, string worktree, string testCommand, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Succeeded || !(result.Kind == AgentFailureKind.Timeout || Pool.AgentTimeout.IsTimeout(result.Error)))
        {
            return result;
        }

        var calls = await ReadCallsAsync(Path.Combine(runDirectory, "hook-log.jsonl"), ct).ConfigureAwait(false);
        var shell = calls.Where(c => c.Tool == "Bash" && c.Allowed && c.Command is not null).TakeLast(TestLoopCalls).ToList();
        var loop = shell.Count == TestLoopCalls && shell.All(c => ToolPolicyEvaluator.IsWholeTestSuite(c.Command!, testCommand));

        var text = new StringBuilder(result.Error);
        text.Append("\nLast tool calls:");
        if (calls.Count == 0)
        {
            text.Append("\n  (none logged)");
        }

        foreach (var call in calls.TakeLast(ShownCalls))
        {
            Append(text, $"{call.Time} {call.Tool} {(call.Allowed ? "allowed" : "denied")} {call.Command}".TrimEnd());
        }

        text.Append("\nWorktree diff stat:");
        var stat = await DiffStatAsync(worktree, ct).ConfigureAwait(false);
        foreach (var line in stat.Count > ShownLines ? [.. stat.Take(ShownLines - 1), stat[^1]] : stat)
        {
            Append(text, line);
        }

        return result with { Error = text.ToString(), Kind = loop ? AgentFailureKind.TestLoop : result.Kind };
    }

    // The error text is also read by the checks for a usage limit or a lost sign-in. A command or a file name must not pass for one.
    private static void Append(StringBuilder text, string line)
    {
        line = line.ReplaceLineEndings(" ");
        text.Append("\n  ").Append(Evals.InfrastructureErrors.Classify(line) is null ? line : "(a line is left out: it reads like an account or machine error)");
    }

    private static async Task<IReadOnlyList<Call>> ReadCallsAsync(string file, CancellationToken ct)
    {
        var calls = new List<Call>();
        try
        {
            if (!File.Exists(file))
            {
                return calls;
            }

            foreach (var line in await File.ReadAllLinesAsync(file, ct).ConfigureAwait(false))
            {
                try
                {
                    using var entry = JsonDocument.Parse(line);
                    var root = entry.RootElement;
                    string? Get(string name) =>
                        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                    calls.Add(new Call(Get("time") ?? string.Empty, Get("tool") ?? "(unknown)", Get("decision") == "allow", Get("command")));
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    // A line cut off when the run was killed.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The report is advice; a log that cannot be read leaves the calls found so far.
        }

        return calls;
    }

    // Tracked changes against HEAD, then the new files git does not know yet.
    private static async Task<IReadOnlyList<string>> DiffStatAsync(string worktree, CancellationToken ct)
    {
        try
        {
            // Hooks and core.fsmonitor are off in GitClient.RunAsync (ADR 0327).
            var diff = await Autopilot.Core.Git.GitClient.RunAsync(worktree, ["-c", "core.quotepath=false", "diff", "--stat", "HEAD"], ct).ConfigureAwait(false);
            var untracked = await Autopilot.Core.Git.GitClient.RunAsync(worktree, ["-c", "core.quotepath=false", "ls-files", "--others", "--exclude-standard"], ct).ConfigureAwait(false);
            if (!diff.Succeeded || !untracked.Succeeded)
            {
                return ["(git could not read the worktree)"];
            }

            static IEnumerable<string> Lines(string output) => output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim());
            List<string> lines = [.. Lines(untracked.StandardOutput).Select(f => $"new file: {f}"), .. Lines(diff.StandardOutput)];
            return lines.Count > 0 ? lines : ["(no changes)"];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [$"(git could not read the worktree: {ex.Message})"];
        }
    }
}
