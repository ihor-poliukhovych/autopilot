using System.Text;
using Autopilot.Core.Gate;
using Autopilot.Core.Process;

namespace Autopilot.Core.Facts;

public sealed partial class GateFactsCollector
{
    /// <summary>The slots that cap the gate test steps of the machine (<c>gate.maxConcurrentTestSteps</c>). Tests give their own.</summary>
    public GateTestSlots TestSlots { get; init; } = GateTestSlots.Shared;

    /// <summary>Takes a test-step slot, writing one line to the gate progress when it has to wait for another gate. The slot is released when the result is disposed.</summary>
    private Task<IDisposable> TestSlotAsync(string label, CancellationToken ct) =>
        TestSlots.AcquireAsync(config.Gate.MaxConcurrentTestSteps, () => GateProgress.Current?.Note($"{label} test {GateTestSlots.WaitingText}"), ct);

    /// <summary>Reports a check of the branch's checkout; the base's build and tests judge nothing of the change.</summary>
    private static void ReportHead(string label, string check, bool passed)
    {
        if (label == "gate-head")
        {
            GateProgress.Current?.Check(check, passed);
        }
    }

    /// <summary>
    /// Runs one gate command and tells the gate's <see cref="GateProgress"/> (when there is one) that it started and how it
    /// ended, so the run log and the pool status show what the gate is doing while it runs (task 919).
    /// </summary>
    private async Task<T> Tracked<T>(string label, string step, string command, Func<Task<T>> run, Func<T, string> outcome)
    {
        var progress = GateProgress.Current;
        if (progress is null)
        {
            return await run().ConfigureAwait(false);
        }

        // The branch's build and tests are the Builds and Tests pass checks of the gate: they show as running while they run (#582).
        if (label == "gate-head" && step is "build" or "test")
        {
            progress.CheckStarted(step == "build" ? GateCheckLog.Builds : GateCheckLog.Tests);
        }

        var started = progress.Started(label, step, command, CommandTimeout);
        var ended = "stopped";
        try
        {
            var result = await run().ConfigureAwait(false);
            ended = outcome(result);
            return result;
        }
        finally
        {
            progress.Ended(label, step, started, ended);
        }
    }

    private static string Outcome(ProcessResult result) => result.TimedOut ? "timed out" : $"ended with exit code {result.ExitCode}";

    private static string SetupEnd(SetupOutcome setup) => setup.Skipped ? "skipped, unchanged since the last successful run" : Outcome(setup.Result!);

    private static void AppendLog(StringBuilder log, ProcessResult result)
    {
        var output = result.Output;
        if (output.Length > MaxLogCharsPerStep)
        {
            output = "(earlier output cut)\n" + output[^MaxLogCharsPerStep..];
        }

        log.AppendLine(output);
        log.AppendLine(result.TimedOut ? "-> timed out" : $"-> exit code {result.ExitCode}");
    }
}
