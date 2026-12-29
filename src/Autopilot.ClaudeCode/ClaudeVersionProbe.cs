using System.Collections.Concurrent;
using System.Diagnostics;
using Autopilot.Core.Process;

namespace Autopilot.ClaudeCode;

/// <summary>
/// Reads the output of <c>claude --version</c>. The process starts with the environment of an agent run
/// (<see cref="ClaudeEnvironment.ApplyForRun"/>: the allow-list, the account variables, <c>passEnvironment</c>,
/// auto-memory off), never with all of Autopilot's own variables. Only a successful answer is kept per executable, so
/// a failed, timed-out or cancelled start is asked again by the next run. Nothing here throws: the answer is a
/// courtesy warning and must never make a run fail.
/// </summary>
public sealed class ClaudeVersionProbe
{
    private readonly ConcurrentDictionary<string, string> answers = new(StringComparer.Ordinal);
    private readonly IReadOnlyList<string>? passEnvironment;
    private readonly IReadOnlyList<string> arguments;

    /// <param name="passEnvironment">The project's extra variables, as an agent run gets them.</param>
    /// <param name="arguments">The arguments of the start; <c>--version</c> unless a test says otherwise.</param>
    public ClaudeVersionProbe(IReadOnlyList<string>? passEnvironment = null, IReadOnlyList<string>? arguments = null)
    {
        this.passEnvironment = passEnvironment;
        this.arguments = arguments ?? ["--version"];
    }

    /// <summary>The process-wide probe of the CLI. Its answers live as long as the process.</summary>
    public static ClaudeVersionProbe Shared { get; } = new();

    /// <summary>The version text, or null when the start failed, timed out, was cancelled or printed nothing.</summary>
    public async Task<string?> ReadAsync(string executable, IReadOnlyList<string>? passEnvironmentOverride, CancellationToken ct)
    {
        if (answers.TryGetValue(executable, out var known))
        {
            return known;
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            var startInfo = new ProcessStartInfo(executable) { WorkingDirectory = Environment.CurrentDirectory };
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            ClaudeEnvironment.ApplyForRun(startInfo.Environment, passEnvironmentOverride ?? passEnvironment);
            var result = await ProcessRunner.RunAsync(startInfo, TimeSpan.FromSeconds(10), null, ct).ConfigureAwait(false);
            if (result.ExitCode != 0 || result.TimedOut || string.IsNullOrWhiteSpace(result.StandardOutput))
            {
                return null;
            }

            answers[executable] = result.StandardOutput;
            return result.StandardOutput;
        }
        catch (Exception)
        {
            // Any failure, also one nobody foresaw, is no answer and is not kept.
            return null;
        }
    }
}
