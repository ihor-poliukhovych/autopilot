using System.Globalization;
using System.Text.Json;
using Autopilot.Core.Facts;
using Autopilot.Core.Policy;

namespace Autopilot.ClaudeCode.TestSlots;

/// <summary>How a request for a test slot ended. In every case the command starts.</summary>
public enum AgentTestSlotOutcome
{
    /// <summary>The call is no full test run, or this run has no limit.</summary>
    NotAsked,

    /// <summary>The runner holds a slot for the command.</summary>
    Granted,

    /// <summary>Nobody answers, or the files cannot be used: the command starts without a slot.</summary>
    NoAnswer,

    /// <summary>The longest wait is over: the command starts without a slot.</summary>
    WaitedTooLong,
}

/// <summary>
/// The hook's side of the test slot (ADR 0343). It is asked only after the policy allowed the call, and it has no way to change
/// that decision: it only says when the call may start.
/// </summary>
public static class AgentTestSlotRequest
{
    /// <summary>One line per request in the run folder, for a person who asks why a call took so long.</summary>
    public const string LogFileName = "test-slot-log.txt";

    /// <summary>True for a Bash call that runs the whole test suite in a run with a limit.</summary>
    public static bool Applies(ToolCall call, ToolPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(policy);
        return policy.TestSlotCommand is { } suite
            && string.Equals(call.ToolName, "Bash", StringComparison.Ordinal)
            && call.ToolInput.ValueKind == JsonValueKind.Object
            && call.ToolInput.TryGetProperty("command", out var value) && value.ValueKind == JsonValueKind.String
            && ToolPolicyEvaluator.IsWholeTestSuite(value.GetString()!, suite);
    }

    /// <summary>
    /// Waits for a test slot when the allowed call needs one. Throws only when <paramref name="ct"/> is cancelled; the hook then
    /// ends with a failure, which blocks the call.
    /// </summary>
    public static async Task<AgentTestSlotOutcome> WaitAsync(
        ToolCall call, ToolPolicy policy, string runDirectory, CancellationToken ct, AgentTestSlotTiming? timing = null, TimeProvider? clock = null)
    {
        if (!Applies(call, policy))
        {
            return AgentTestSlotOutcome.NotAsked;
        }

        clock ??= TimeProvider.System;
        var started = clock.GetTimestamp();
        AgentTestSlotOutcome outcome;
        try
        {
            outcome = await AskAsync(call, AgentTestSlotFiles.FolderIn(runDirectory), timing ?? AgentTestSlotTiming.Default, clock, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A limit on the load of the machine is never a reason to lose the call.
            outcome = AgentTestSlotOutcome.NoAnswer;
        }

        Log(runDirectory, outcome, clock.GetElapsedTime(started), clock);
        return outcome;
    }

    private static async Task<AgentTestSlotOutcome> AskAsync(ToolCall call, string folder, AgentTestSlotTiming timing, TimeProvider clock, CancellationToken ct)
    {
        // The runner makes the folder before the agent starts. No folder: nobody would answer.
        if (!Directory.Exists(folder))
        {
            return AgentTestSlotOutcome.NoAnswer;
        }

        var name = AgentTestSlotFiles.NameOf(call.ToolUseId);
        string File(string extension) => Path.Combine(folder, name + extension);

        // Held first: a runner that sees the request can already tell that this hook runs.
        using var alive = GateTestSlots.TryHold(File(AgentTestSlotFiles.Alive));
        if (alive is null || !AgentTestSlotFiles.TryWrite(File(AgentTestSlotFiles.Ask), string.Empty))
        {
            return AgentTestSlotOutcome.NoAnswer;
        }

        var started = clock.GetTimestamp();
        var lastSign = started;
        string? last = null;
        while (true)
        {
            var answer = AgentTestSlotFiles.TryRead(File(AgentTestSlotFiles.Answer));

            // Without the taken file the runner frees the slot as soon as this hook ends, while the command runs. So the hook stays,
            // and with it the slot, and the next look writes again; if that never works, the run goes on as one without a slot.
            if (answer == AgentTestSlotFiles.Go && AgentTestSlotFiles.TryWrite(File(AgentTestSlotFiles.Taken), string.Empty))
            {
                return AgentTestSlotOutcome.Granted;
            }

            if (answer is not null && answer != last)
            {
                last = answer;
                lastSign = clock.GetTimestamp();
            }

            // A request left behind needs no clean-up here: the runner sees that this hook ended without taking the slot.
            if (clock.GetElapsedTime(lastSign) >= timing.NoAnswer)
            {
                return AgentTestSlotOutcome.NoAnswer;
            }

            if (clock.GetElapsedTime(started) >= timing.MaxWait)
            {
                return AgentTestSlotOutcome.WaitedTooLong;
            }

            await Task.Delay(timing.Poll, clock, ct).ConfigureAwait(false);
        }
    }

    private static void Log(string runDirectory, AgentTestSlotOutcome outcome, TimeSpan waited, TimeProvider clock)
    {
        var text = outcome switch
        {
            AgentTestSlotOutcome.Granted => "got a test slot",
            AgentTestSlotOutcome.WaitedTooLong => "started without a test slot: the longest wait is over",
            _ => "started without a test slot: nobody answered, or the files could not be used",
        };
        try
        {
            File.AppendAllText(Path.Combine(runDirectory, LogFileName), string.Create(CultureInfo.InvariantCulture,
                $"{clock.GetUtcNow():yyyy-MM-dd HH:mm:ss'Z'} full test run {text}, waited {(int)waited.TotalSeconds} s{Environment.NewLine}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The line is for a person only.
        }
    }
}
