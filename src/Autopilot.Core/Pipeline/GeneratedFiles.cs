using System.Text.RegularExpressions;
using Autopilot.Core.Git;
using Autopilot.Core.Process;

namespace Autopilot.Core.Pipeline;

/// <summary>Runs one regenerate command: (command, working directory, environment, timeout, token). Tests replace it so that no process starts.</summary>
public delegate Task<ProcessResult> RegenerateRunner(string command, string workingDirectory, IReadOnlyDictionary<string, string?> environment, TimeSpan timeout, CancellationToken ct);

/// <summary>What <see cref="GeneratedFiles.RunAsync"/> did: the commit it made (null when nothing changed) and one message per command that failed.</summary>
public sealed record RegenerateOutcome(string? Commit, IReadOnlyList<string> Failures);

/// <summary>
/// Regenerates the reference files a project generates from its code (<c>commands.regenerate</c>, #659), so a draft never
/// needs a person to regenerate them after the base moved. Every command runs in the worktree; files the commands changed are
/// committed on their own as <see cref="CommitMessage"/>; a file that was uncommitted before them is left out. A command that fails is not a reason to stop: it becomes
/// a finding of the gate that names the command.
/// </summary>
public static partial class GeneratedFiles
{
    public const string CommitMessage = "chore(docs): regenerate reference files";

    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(15);

    /// <summary>The rule id of the gate finding for a failed command.</summary>
    public const string Rule = "generated.regenerate";

    public static async Task<RegenerateOutcome> RunAsync(
        GitClient git, IReadOnlyList<string> commands, string worktree, IReadOnlyDictionary<string, string?> baseEnvironment, RegenerateRunner run, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(run);
        // What was already uncommitted is not the work of a command: no reviewer reads this commit, so it stays out.
        var before = await git.UncommittedPathsAsync(worktree, ct).ConfigureAwait(false);
        var failures = new List<string>();
        foreach (var raw in commands ?? [])
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var (environment, command) = Split(raw, baseEnvironment);
            string? problem;
            try
            {
                var result = await run(command, worktree, environment, Timeout, ct).ConfigureAwait(false);
                problem = result.Succeeded ? null : result.TimedOut ? "timed out" : $"exit code {result.ExitCode}: {Tail(result)}";
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                problem = "could not be run: " + ex.Message;
            }

            if (problem is not null)
            {
                failures.Add($"The command \"{raw.Trim()}\" that regenerates generated files failed ({problem}). Run it and commit the files it changes.");
            }
        }

        var commit = await git.CommitAllAsync(worktree, CommitMessage, ct, dropRunOutput: true, leaveOut: before).ConfigureAwait(false);
        return new RegenerateOutcome(commit, failures);
    }

    /// <summary>
    /// Splits leading <c>NAME=value</c> words off a command, because <c>VAR=1 cmd</c> is not understood by every shell
    /// (cmd.exe does not): they become environment variables of the child, so one setting works on every platform.
    /// </summary>
    public static (IReadOnlyDictionary<string, string?> Environment, string Command) Split(string raw, IReadOnlyDictionary<string, string?> baseEnvironment)
    {
        var environment = new Dictionary<string, string?>(baseEnvironment, StringComparer.Ordinal);
        var rest = raw.Trim();
        while (LeadingAssignment().Match(rest) is { Success: true } m)
        {
            environment[m.Groups[1].Value] = m.Groups[2].Value;
            rest = rest[m.Length..].TrimStart();
        }

        return (environment, rest);
    }

    private static string Tail(ProcessResult result)
    {
        var text = (result.Output ?? string.Empty).Trim();
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(" | ", lines.TakeLast(3));
    }

    [GeneratedRegex(@"^([A-Za-z_][A-Za-z0-9_]*)=(\S*)\s+(?=\S)", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingAssignment();
}
