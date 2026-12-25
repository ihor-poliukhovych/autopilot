using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Autopilot.Core.Policy;

/// <summary>
/// The stall check of a run. The PreToolUse hook is a new process for every call, so the state lives in a file next to the
/// call counter: how many calls in a row made no progress, and what the worktree looked like at the last call. Progress is
/// a change of the worktree (a file written, deleted or edited) or a call of the project's own build or test command (its
/// result is new). When the number of calls without progress reaches <see cref="ToolPolicy.StallCalls"/> the call is denied,
/// with a message that says it is a stall and not the hard ceiling.
/// </summary>
public static class StallTracker
{
    public const string FileName = "stall.state";

    private static readonly HashSet<string> WriteTools = new(["Edit", "Write", "MultiEdit", "NotebookEdit"], StringComparer.Ordinal);

    private sealed record State(int Quiet, string Signature);

    /// <summary>
    /// Records one tool call and returns the reason to deny it when the run stalled, else null. Fails open: when the state or
    /// the worktree cannot be read, the call counts as progress, so a broken check never stops a working run.
    /// </summary>
    public static string? Check(ToolCall call, ToolPolicy policy, string stateFile, Func<string, string?>? signature = null)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.StallCalls <= 0 || string.Equals(call.ToolName, ToolPolicyEvaluator.StructuredOutputTool, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var now = (signature ?? WorktreeSignature)(policy.WorktreeRoot);
            var progress = now is null || IsProjectCheck(call, policy);
            var quiet = Update(stateFile, now ?? Guid.NewGuid().ToString("N"), progress);
            // A file write is never denied: it is the way out of a stall, and the work a run has must be saved (ADR 0216).
            return quiet >= policy.StallCalls && !WriteTools.Contains(call.ToolName)
                ? $"stall check: {quiet} tool calls in a row with no new file change and no new build or test run (the limit is {policy.StallCalls}). " +
                  "Change a file, run the build or the tests, or give your final answer now."
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>True when the call is a Bash call of the project's own build or test command (or its setup).</summary>
    public static bool IsProjectCheck(ToolCall call, ToolPolicy policy)
    {
        if (!string.Equals(call.ToolName, "Bash", StringComparison.Ordinal)
            || call.ToolInput.ValueKind != JsonValueKind.Object
            || !call.ToolInput.TryGetProperty("command", out var value) || value.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var command = value.GetString()!.Trim();

        // Where the whole suite is left to the gate, a filtered run is the agent's test run.
        if (policy.GateOnlyTestCommand is { Length: > 0 } suite && command.StartsWith("dotnet test ", StringComparison.Ordinal)
            && !ToolPolicyEvaluator.IsWholeTestSuite(command, suite))
        {
            return true;
        }

        return (policy.ConfiguredCommands ?? []).Select(c => c?.Trim()).Any(c =>
            !string.IsNullOrEmpty(c) && (command.Equals(c, StringComparison.Ordinal) || command.StartsWith(c + " ", StringComparison.Ordinal)));
    }

    // Returns the number of calls in a row without progress, this one included. The state file is held exclusively while it is
    // read and written, because a model may start two tool calls at once.
    private static int Update(string stateFile, string signature, bool progress)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(stateFile));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var stream = new FileStream(stateFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                State? before = null;
                using (var reader = new StreamReader(stream, Encoding.UTF8, true, leaveOpen: true))
                {
                    var text = reader.ReadToEnd().Trim();
                    if (text.Length > 0)
                    {
                        before = JsonSerializer.Deserialize<State>(text);
                    }
                }

                // The first call has nothing to compare with: it starts the count.
                var changed = before is null || !string.Equals(before.Signature, signature, StringComparison.Ordinal);
                var quiet = progress || changed ? 0 : before!.Quiet + 1;
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new State(quiet, signature)));
                stream.Position = 0;
                stream.SetLength(0);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
                return quiet;
            }
            catch (IOException) when (clock.Elapsed < TimeSpan.FromSeconds(30))
            {
                Thread.Sleep(10 + Random.Shared.Next(20));
            }
            catch (UnauthorizedAccessException) when (clock.Elapsed < TimeSpan.FromSeconds(30))
            {
                Thread.Sleep(10 + Random.Shared.Next(20));
            }
        }
    }

    /// <summary>
    /// A hash of what git reports as changed in the worktree plus the size and time of each changed file, so editing a file
    /// again changes it. Null when git cannot say.
    /// </summary>
    public static string? WorktreeSignature(string worktree)
    {
        var info = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = worktree,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-c", "core.quotepath=false", "status", "--porcelain", "-z", "--untracked-files=all" })
        {
            info.ArgumentList.Add(argument);
        }

        Autopilot.Core.Process.GitExecutable.Apply(info);

        using var process = System.Diagnostics.Process.Start(info);
        if (process is null)
        {
            return null;
        }

        var output = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        if (!process.WaitForExit(20_000) || process.ExitCode != 0)
        {
            return null;
        }

        var text = new StringBuilder();
        foreach (var entry in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            text.Append(entry).Append('\n');
            if (entry.Length > 3)
            {
                var path = Path.Combine(worktree, entry[3..]);
                if (File.Exists(path))
                {
                    var file = new FileInfo(path);
                    text.Append(file.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)).Append('\n');
                }
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}
