using System.Text;
using Autopilot.Core.Gate;
using Autopilot.Core.Process;

namespace Autopilot.Core.Facts;

// No command of the gate is longer than a command line may be (issue 973).
public sealed partial class GateFactsCollector
{
    /// <summary>
    /// Runs the test classes on the base, in several commands when they do not fit one command line: each class is in exactly
    /// one, and every command writes under <paramref name="results"/>, so they are read together. Returns whether all commands
    /// passed, or null when the run was not possible.
    /// </summary>
    private async Task<bool?> RunClassesOnBaseAsync(IReadOnlyList<string> classes, string path, string results, StringBuilder log, CancellationToken ct, bool extraSlot = false)
    {
        // Namespace-qualified and ending in ".", so a short helper name cannot match unrelated tests.
        var parts = classes.Select(c => "FullyQualifiedName~" + c + ".").ToList();
        var plain = IsDotnetTest(config.Commands.Test) ? config.Commands.Test.Trim() : "dotnet test";
        var batches = FilterBatches(parts, Math.Min(GateScopeSelector.MaxFilterLength, CommandLineLimit.MaxCommandLength - plain.Length - " --filter \"\"".Length));
        var succeeded = true;
        using var slot = await TestSlotAsync("gate-basetests", ct, extraSlot).ConfigureAwait(false);
        for (var i = 0; i < batches.Count; i++)
        {
            var folder = batches.Count == 1 ? results : Path.Combine(results, $"b{i}");
            Directory.CreateDirectory(folder);
            var command = TrxTestCounts.WithTrxLogger($"{plain} --filter \"{batches[i]}\"", folder)!;
            log.AppendLine($"== gate-basetests: {command}");
            var test = await Tracked("gate-basetests", "test", command, () => Shell(command, path, ct), Outcome).ConfigureAwait(false);
            AppendLog(log, test);
            if (test.TimedOut)
            {
                log.AppendLine("== gate-basetests: the test run timed out on the base, so the run was not possible");
                return null;
            }

            if (!test.Succeeded && CommandLineLimit.Refused(test.Output))
            {
                log.AppendLine("== gate-basetests: the command line is too long for the shell, so the run was not possible");
                return null;
            }

            succeeded &= test.Succeeded;
        }

        return succeeded;
    }

    /// <summary>
    /// Runs the classes on the base and reads the result. A small run uses the extra slot (ADR 0286); when it gives no failed test
    /// (timeout, crash, no result), it is run again in the normal queue and only that result is returned.
    /// </summary>
    private async Task<(bool? Succeeded, TrxCounts Counts, IReadOnlyList<string> Failed)> RunBaseWithExtraSlotAsync(
        IReadOnlyList<string> classes, string path, string results, StringBuilder log, CancellationToken ct)
    {
        var small = classes.Count <= GateTestSlots.MaxExtraClasses;
        while (true)
        {
            var started = DateTime.UtcNow.AddSeconds(-2);
            var succeeded = await RunClassesOnBaseAsync(classes, path, results, log, ct, small).ConfigureAwait(false);
            var counts = succeeded is null ? new TrxCounts(0, 0, 0, 0) : ReadCounts(results, started, log);
            IReadOnlyList<string> failed = succeeded is null ? [] : TrxTestCounts.FailedTests(results, started);
            if (!small || (succeeded is not null && (failed.Count > 0 || (counts.Found && succeeded == true))))
            {
                return (succeeded, counts, failed);
            }

            log.AppendLine("== gate-basetests: the run in the extra slot gave no failed test, so it is run again in the normal queue");
            DeleteFolder(results);
            Directory.CreateDirectory(results);
            small = false;
        }
    }

    /// <summary>Joins the filter parts with '|' into filters of at most <paramref name="maxLength"/> characters, in order. No part is left out.</summary>
    private static List<string> FilterBatches(IReadOnlyList<string> parts, int maxLength)
    {
        var batches = new List<string>();
        foreach (var part in parts)
        {
            if (batches.Count > 0 && batches[^1].Length + 1 + part.Length <= maxLength)
            {
                batches[^1] += "|" + part;
            }
            else
            {
                batches.Add(part);
            }
        }

        return batches;
    }

    // A filter that does not fit the command line with the rest of the command is left off (issue 973): the project then runs whole,
    // which is more tests, never fewer. The other parts of the command stay.
    private TestPlan WithoutTooLongFilters(TestPlan plan)
    {
        var tooLong = plan.TestFilters
            .Where(f => AffectedTestCommand(config.Commands.Test, f.Key, plan.UnfilteredTestProjects.Contains(f.Key, StringComparer.OrdinalIgnoreCase), f.Value).Length
                > CommandLineLimit.MaxCommandLength)
            .Select(f => f.Key)
            .Order(StringComparer.Ordinal)
            .ToList();
        return tooLong.Count == 0
            ? plan
            : plan with
            {
                TestFilters = plan.TestFilters.Where(f => !tooLong.Contains(f.Key)).ToDictionary(f => f.Key, f => f.Value, StringComparer.OrdinalIgnoreCase),
                Description = plan.Description + $"; all tests run in {string.Join(", ", tooLong)}: the filter is too long for a command line",
            };
    }
}
