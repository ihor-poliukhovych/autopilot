using Autopilot.Core;

namespace Autopilot.ClaudeCode.Tests;

/// <summary>
/// Test-only <see cref="IAgentRunner"/> that makes no model, network or process call. Each request is answered with the
/// next fixture of the list, passed through <see cref="ClaudeResultParser.Parse"/> (the path <c>ClaudeCodeRunner</c>
/// uses). Fixtures are read from the test output's <c>Fixtures</c> folder by a path relative to it, so the runner uses no
/// absolute path, clock or network. When the list is used up, the last fixture answers again.
/// </summary>
public sealed class ReplayAgentRunner : IAgentRunner
{
    /// <summary>One stored output: a path under <c>Fixtures</c> (forward slashes) and the exit code of the recorded run.</summary>
    public sealed record Step(string Fixture, int ExitCode = 0);

    private readonly List<Step> _steps;
    private int _next;

    public ReplayAgentRunner(IEnumerable<Step> steps) => _steps = [.. steps];

    public ReplayAgentRunner(string fixture, int exitCode = 0)
        : this([new Step(fixture, exitCode)])
    {
    }

    /// <summary>Requests answered so far.</summary>
    public int Calls => Volatile.Read(ref _next);

    public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
    {
        int index = Math.Min(Interlocked.Increment(ref _next) - 1, _steps.Count - 1);
        return Task.FromResult(Replay(_steps[index], !string.IsNullOrWhiteSpace(request.OutputJsonSchema)));
    }

    public static AgentRunResult Replay(Step step, bool expectStructuredOutput) =>
        ClaudeResultParser.Parse(
            File.ReadAllText(Path.Combine([AppContext.BaseDirectory, "Fixtures", .. step.Fixture.Split('/')])),
            string.Empty,
            step.ExitCode,
            TimeSpan.FromSeconds(1),
            expectStructuredOutput);
}
