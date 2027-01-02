using System.Text;
using System.Text.Json;

namespace Autopilot.Core.Policy;

/// <summary>
/// Stops a run that repeats a test suite longer than one shell command may run. The PreToolUse hook only sees the start of a
/// call, so the time of a test run is the time from its start to the next tool call. After <see cref="SlowRunsAllowed"/>
/// unfiltered runs of at least <see cref="SlowRun"/>, further unfiltered runs are denied. The state lives in a file next to
/// the call counter, because the hook is a new process for every call.
/// </summary>
public static class TestRunGuard
{
    public const string FileName = "test-runs.state";

    public const int SlowRunsAllowed = 3;

    /// <summary>"About the 10-minute shell limit": a little under it, so a run stopped at the limit always counts.</summary>
    public static readonly TimeSpan SlowRun = TimeSpan.FromMinutes(9.5);

    private sealed record State(int Slow, DateTimeOffset? Started);

    /// <summary>
    /// The test run that <see cref="Check"/> recorded starts only now: it waited for a test slot, and the wait is not its time
    /// (ADR 0343).
    /// </summary>
    public static void StartsNow(string stateFile, DateTimeOffset now)
    {
        try
        {
            if (File.Exists(stateFile) && JsonSerializer.Deserialize<State>(File.ReadAllText(stateFile)) is { Started: not null } state)
            {
                File.WriteAllText(stateFile, JsonSerializer.Serialize(state with { Started = now }));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Like the check itself: a state that cannot be used never stops a run.
        }
    }

    /// <summary>
    /// Records one tool call and returns the reason to deny it, or null. <paramref name="allowed"/> says whether the other
    /// checks let the call through: only such a call runs and is timed. Fails open when the state cannot be read or written.
    /// </summary>
    public static string? Check(ToolCall call, ToolPolicy policy, string stateFile, DateTimeOffset now, bool allowed)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.GuardedTestCommand?.Trim() is not { Length: > 0 } suite)
        {
            return null;
        }

        var wholeSuite = string.Equals(call.ToolName, "Bash", StringComparison.Ordinal)
            && call.ToolInput.ValueKind == JsonValueKind.Object
            && call.ToolInput.TryGetProperty("command", out var value) && value.ValueKind == JsonValueKind.String
            && ToolPolicyEvaluator.IsWholeTestSuite(value.GetString()!, suite);

        try
        {
            using var stream = new FileStream(stateFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var state = new State(0, null);
            using (var reader = new StreamReader(stream, Encoding.UTF8, true, leaveOpen: true))
            {
                var text = reader.ReadToEnd().Trim();
                if (text.Length > 0)
                {
                    state = JsonSerializer.Deserialize<State>(text) ?? state;
                }
            }

            var slow = state.Started is { } started && now - started >= SlowRun ? state.Slow + 1 : state.Slow;
            var deny = wholeSuite && allowed && slow >= SlowRunsAllowed;
            var next = new State(slow, wholeSuite && allowed && !deny ? now : null);

            stream.Position = 0;
            stream.SetLength(0);
            stream.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(next)));

            return deny
                ? $"{slow} unfiltered test runs each took about the 10-minute shell limit, so no more are allowed in this run. " +
                  "Run only the tests of your change with --filter, for example 'dotnet test <project> --filter <TestClass>'."
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
