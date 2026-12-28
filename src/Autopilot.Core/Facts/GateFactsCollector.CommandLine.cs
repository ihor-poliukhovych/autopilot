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
    private async Task<bool?> RunClassesOnBaseAsync(IReadOnlyList<string> classes, string path, string results, StringBuilder log, CancellationToken ct)
    {
        // A small run takes the extra slot and does not wait behind a full test step; a result that says nothing is repeated in the
        // normal queue and only that one counts (ADR 0290).
        if (classes.Count is > 0 and <= GateTestSlots.SmallRunMaxClasses)
        {
            var first = true;
            return await GateTestSlots.RunSmallAsync(
                async slot =>
                {
                    if (!first)
                    {
                        DeleteFolder(results);
                        Directory.CreateDirectory(results);
                    }

                    first = false;
                    return await RunClassesInSlotAsync(classes, path, results, log, slot == GateTestSlots.ExtraSlotName, ct).ConfigureAwait(false);
                },
                slot => TestSlotAsync("gate-basetests", ct, slot),
                text => GateProgress.Current?.Note($"gate-basetests {text}")).ConfigureAwait(false);
        }

        using var normal = await TestSlotAsync("gate-basetests", ct).ConfigureAwait(false);
        return (await RunClassesInSlotAsync(classes, path, results, log, false, ct).ConfigureAwait(false)).Value;
    }

    private async Task<(bool? Value, bool Untrusted)> RunClassesInSlotAsync(IReadOnlyList<string> classes, string path, string results, StringBuilder log, bool extra, CancellationToken ct)
    {
        // Namespace-qualified and ending in ".", so a short helper name cannot match unrelated tests.
        var parts = classes.Select(c => "FullyQualifiedName~" + c + ".").ToList();
        var plain = IsDotnetTest(config.Commands.Test) ? config.Commands.Test.Trim() : "dotnet test";
        var batches = FilterBatches(parts, Math.Min(GateScopeSelector.MaxFilterLength, CommandLineLimit.MaxCommandLength - plain.Length - " --filter \"\"".Length));
        var succeeded = true;
        var started = TimeProvider.System.GetUtcNow().UtcDateTime.AddSeconds(-2);
        for (var i = 0; i < batches.Count; i++)
        {
            var folder = batches.Count == 1 ? results : Path.Combine(results, $"b{i}");
            Directory.CreateDirectory(folder);
            var command = TrxTestCounts.WithTrxLogger($"{plain} --filter \"{batches[i]}\"", folder)!;
            log.AppendLine($"== gate-basetests: {command}");
            var test = await Tracked("gate-basetests", "test", command, () => Shell(command, path, ct), Outcome).ConfigureAwait(false);
            AppendLog(log, test);
            var untrusted = extra && SaysNothing(test, test.Succeeded ? 0 : TrxTestCounts.FailedTests(folder, started).Count);
            if (test.TimedOut)
            {
                log.AppendLine("== gate-basetests: the test run timed out on the base, so the run was not possible");
                return (null, untrusted);
            }

            if (!test.Succeeded && CommandLineLimit.Refused(test.Output))
            {
                log.AppendLine("== gate-basetests: the command line is too long for the shell, so the run was not possible");
                return (null, false);
            }

            if (untrusted)
            {
                log.AppendLine("== gate-basetests: the run in the extra test slot proves nothing");
                return (null, true);
            }

            succeeded &= test.Succeeded;
        }

        return (succeeded, false);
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
