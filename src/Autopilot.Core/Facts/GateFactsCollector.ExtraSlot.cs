using System.Text;
using Autopilot.Core.Gate;

namespace Autopilot.Core.Facts;

// The small run of the new tests on the base in the extra test slot (ADR 0290, ADR 0347).
public sealed partial class GateFactsCollector
{
    /// <summary>The suffix of the results folder of the run that is repeated at once in the extra slot.</summary>
    private const string AtOnceSuffix = "-at-once";

    /// <summary>
    /// Runs the classes in the extra slot, which the caller holds. A run that proves something about the code counts at once. One that
    /// does not is repeated at once, and counts when both runs failed in the same way (<see cref="SameFailure"/>) or the repeat passes.
    /// Otherwise <c>Untrusted</c> is true and the run goes to the normal queue. All runs here share one
    /// <c>gate.commandTimeoutMinutes</c>, so the slot is never held for longer than one command may take.
    /// </summary>
    private async Task<((bool?, string, string?) Value, bool Untrusted)> RunInExtraSlotAsync(IReadOnlyList<string> classes, string path, string results, Action<string> met, StringBuilder log, CancellationToken ct)
    {
        void Say(string text)
        {
            log.AppendLine($"== gate-basetests: {text}");
            GateProgress.Current?.Note($"gate-basetests {text}");
        }

        try
        {
            var started = Clock.GetTimestamp();
            TimeSpan Left() => CommandTimeout - Clock.GetElapsedTime(started);

            var first = await RunClassesInSlotAsync(classes, path, results, true, met, log, ct, Left).ConfigureAwait(false);
            if (first.WhyNot is null || first.Refused)
            {
                return ((first.Value, results, first.Environment), false);
            }

            Say($"refused the run in the extra test slot: {first.WhyNot}");
            var left = Left();
            if (first.Incomparable is { } never)
            {
                Say($"does not repeat the run at once: {never}");
                return ((first.Value, results, first.Environment), true);
            }

            if (left < CommandTimeout - left)
            {
                Say("does not repeat the run at once: a second run does not fit in the time limit of the extra test slot");
                return ((first.Value, results, first.Environment), true);
            }

            var folder = results + AtOnceSuffix;
            Say("repeats the run at once in the extra test slot");
            var second = await RunClassesInSlotAsync(classes, path, folder, true, met, log, ct, Left).ConfigureAwait(false);
            var value = (second.Value, folder, second.Environment);
            if (second.Incomparable is null && second.Value == true)
            {
                Say("accepted the repeat in the extra test slot: it passes");
                return (value, false);
            }

            if ((second.Incomparable ?? SameFailure.Difference(results, folder)) is { } difference)
            {
                Say($"did not accept the repeat in the extra test slot: {difference}");
                return (value, true);
            }

            Say("accepted the repeat in the extra test slot: the same tests failed in the same way");
            return (value, false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.AppendLine($"== gate-basetests: the run in the extra test slot failed: {ex.Message}");
            return ((null, results, null), true);
        }
    }
}
