using Autopilot.ClaudeCode;
using Autopilot.Core;
using Autopilot.Core.Config;

namespace Autopilot.Cli.Tests;

/// <summary>
/// One stored Claude Code output for the <see cref="ReplayAgentRunner"/>: a file under
/// <c>tests/Autopilot.ClaudeCode.Tests/Fixtures</c>, the role (and optionally a piece of the output schema) it answers, and
/// an optional <see cref="Effect"/> that stands in for the files the recorded run wrote (a replay changes no file by itself).
/// </summary>
public sealed record ReplayStep(
    string Name,
    string Fixture,
    AgentRole? Role = null,
    string? SchemaContains = null,
    int ExitCode = 0,
    Action<AgentRunRequest>? Effect = null);

/// <summary>A request has no stored output left. The runner never falls back to a real one.</summary>
public sealed class ReplayMissingException(string message) : InvalidOperationException(message);

/// <summary>
/// Test-only <see cref="IAgentRunner"/> that starts no process and calls no model. It answers each request with the next
/// unused stored output whose role (and schema text) matches, in the order the steps are listed, and turns it into an
/// <see cref="AgentRunResult"/> through <see cref="ClaudeResultParser.Parse"/>, the path <c>ClaudeCodeRunner</c> uses.
/// A request with nothing left throws <see cref="ReplayMissingException"/>.
/// </summary>
public sealed class ReplayAgentRunner(IEnumerable<ReplayStep> steps) : IAgentRunner
{
    private readonly List<ReplayStep> _unused = [.. steps];
    private readonly List<(AgentRole Role, string Step)> _calls = [];

    /// <summary>Every request answered so far: its role and the name of the step that answered it, in order.</summary>
    public IReadOnlyList<(AgentRole Role, string Step)> Calls
    {
        get
        {
            lock (_calls)
            {
                return [.. _calls];
            }
        }
    }

    /// <summary>The steps that were never asked for.</summary>
    public IReadOnlyList<string> Unused
    {
        get
        {
            lock (_calls)
            {
                return [.. _unused.Select(s => s.Name)];
            }
        }
    }

    public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
    {
        ReplayStep step;
        lock (_calls)
        {
            int index = _unused.FindIndex(s =>
                (s.Role is null || s.Role == request.Role)
                && (s.SchemaContains is null || request.OutputJsonSchema?.Contains(s.SchemaContains, StringComparison.Ordinal) == true));
            if (index < 0)
            {
                throw new ReplayMissingException(
                    $"No replay left for a {request.Role} request (call {_calls.Count + 1}, schema {(request.OutputJsonSchema is null ? "none" : "given")}). "
                    + $"Answered so far: {string.Join(", ", _calls.Select(c => $"{c.Role}:{c.Step}"))}.");
            }

            step = _unused[index];
            _unused.RemoveAt(index);
            _calls.Add((request.Role, step.Name));
        }

        step.Effect?.Invoke(request);
        return Task.FromResult(Replay(step, request));
    }

    /// <summary>The runner's own parsing of a stored output; the schema decides whether a structured output is expected.</summary>
    public static AgentRunResult Replay(ReplayStep step, AgentRunRequest request) =>
        ClaudeResultParser.Parse(
            File.ReadAllText(Path.Combine(FixturesFolder(), step.Fixture.Replace('/', Path.DirectorySeparatorChar))),
            string.Empty,
            step.ExitCode,
            TimeSpan.FromSeconds(1),
            expectStructuredOutput: !string.IsNullOrWhiteSpace(request.OutputJsonSchema));

    /// <summary><c>tests/Autopilot.ClaudeCode.Tests/Fixtures</c>, found above the test folder (this project does not copy it).</summary>
    public static string FixturesFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string folder = Path.Combine(dir.FullName, "tests", "Autopilot.ClaudeCode.Tests", "Fixtures");
            if (Directory.Exists(folder))
            {
                return folder;
            }
        }

        throw new DirectoryNotFoundException("tests/Autopilot.ClaudeCode.Tests/Fixtures was not found above the test folder.");
    }
}
