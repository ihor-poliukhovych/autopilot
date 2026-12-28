using System.Text;
using Autopilot.Core.Gate;
using Autopilot.Core.Process;

namespace Autopilot.Core.Facts;

public sealed partial class GateFactsCollector
{
    /// <summary>The slots that cap the gate test steps (<c>gate.maxConcurrentTestSteps</c>): those of the workspace folder for a registered project.</summary>
    public GateTestSlots TestSlots { get; init; } = GateTestSlots.Shared;

    /// <summary>
    /// Takes a test-step slot. A gate that has to wait writes it to the gate progress, which shows the wait on the pool slot and
    /// reports how long it took. The slot is released when the result is disposed.
    /// </summary>
    private async Task<IDisposable> TestSlotAsync(string label, CancellationToken ct, string slot = GateTestSlots.NormalSlotName)
    {
        var progress = GateProgress.Current;
        IDisposable? wait = null;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var extra = slot == GateTestSlots.ExtraSlotName;
        try
        {
            var lease = await (extra ? TestSlots.Extra : TestSlots).AcquireAsync(extra ? 1 : config.Gate.MaxConcurrentTestSteps,
                () =>
                {
                    progress?.Note($"{label} test {GateTestSlots.WaitingText}");
                    wait = progress?.SlotWait(label);
                },
                ct,
                reason => progress?.Note($"the test slot folder cannot be used, so only this process's limit holds: {reason}")).ConfigureAwait(false);
            var waited = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            progress?.Note($"{label} test slot: {slot}, waited {(int)waited.TotalSeconds} s");
            return lease;
        }
        finally
        {
            wait?.Dispose();
        }
    }

    /// <summary>
    /// Whether a failed test command of a small base run says nothing (ADR 0290): it timed out, its test host crashed, or it failed
    /// with no failed test and no compile error. Run in the extra slot, such a result is repeated in the normal queue.
    /// </summary>
    internal static bool SaysNothing(ProcessResult test, int failedTests)
    {
        if (test.TimedOut)
        {
            return true;
        }

        if (test.Succeeded)
        {
            return false;
        }

        if (test.Output.Contains("crashed", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return failedTests == 0 && !System.Text.RegularExpressions.Regex.IsMatch(test.Output, @"error (CS|MSB|NETSDK|NU)\d+", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// The test slot of one build-and-test run: taken before its first test step and kept until the run ends, so the always-run
    /// tests and the full test step that follows them at once do not queue twice.
    /// </summary>
    private sealed class TestSlotHold(GateFactsCollector owner, CancellationToken ct) : IDisposable
    {
        private IDisposable? _slot;

        public async Task TakeAsync(string label) => _slot ??= await owner.TestSlotAsync(label, ct).ConfigureAwait(false);

        public void Dispose() => _slot?.Dispose();
    }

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
