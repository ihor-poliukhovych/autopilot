using System.Text;
using Autopilot.Core.Gate;
using Autopilot.Core.Process;

namespace Autopilot.Core.Facts;

// No command of the gate is longer than a command line may be (issue 973).
public sealed partial class GateFactsCollector
{
    /// <summary>The suffix of the results folder of a repeated run, after the folder of the first run.</summary>
    private const string RepeatSuffix = "-again";

    /// <summary>
    /// Runs the test classes on the base, in several commands when they do not fit one command line: each class is in exactly
    /// one, and every command writes under one folder, so they are read together. Returns whether all commands passed (null
    /// when the run was not possible) and the folder whose result files are those of that run: <paramref name="results"/>, or
    /// for a repeated run a new one beside it (<see cref="RepeatSuffix"/>).
    /// </summary>
    private async Task<(bool? Succeeded, string Results)> RunClassesOnBaseAsync(IReadOnlyList<string> classes, string path, string results, StringBuilder log, CancellationToken ct)
    {
        // A small run takes the extra slot and does not wait behind a full test step. There only a pass counts: every other run is
        // repeated in the normal queue and only the repeat counts (ADR 0290).
        if (classes.Count is > 0 and <= GateTestSlots.SmallRunMaxClasses)
        {
            return await GateTestSlots.RunSmallAsync<(bool?, string)>(
                async slot =>
                {
                    if (slot != GateTestSlots.ExtraSlotName)
                    {
                        var repeat = results + RepeatSuffix;
                        var (again, _) = await RunClassesInSlotAsync(classes, path, repeat, log, ct).ConfigureAwait(false);
                        return ((again, repeat), false);
                    }

                    try
                    {
                        var (value, refused) = await RunClassesInSlotAsync(classes, path, results, log, ct).ConfigureAwait(false);
                        var passed = value == true && PassedInResults(results, log);
                        return ((value, results), !passed && !refused);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        log.AppendLine($"== gate-basetests: the run in the extra test slot failed: {ex.Message}");
                        return ((null, results), true);
                    }
                },
                slot => TestSlotAsync("gate-basetests", ct, slot),
                text => GateProgress.Current?.Note($"gate-basetests {text}")).ConfigureAwait(false);
        }

        using var normal = await TestSlotAsync("gate-basetests", ct).ConfigureAwait(false);
        return ((await RunClassesInSlotAsync(classes, path, results, log, ct).ConfigureAwait(false)).Value, results);
    }

    /// <summary>Whether the result files under <paramref name="results"/> are there and name no failed test.</summary>
    private bool PassedInResults(string results, StringBuilder log) =>
        ReadCounts(results, DateTime.MinValue, log).Found && TrxTestCounts.FailedTests(results, DateTime.MinValue).Count == 0;

    /// <summary>One run of the classes. <c>Refused</c>: the shell did not start a command because its line is too long.</summary>
    private async Task<(bool? Value, bool Refused)> RunClassesInSlotAsync(IReadOnlyList<string> classes, string path, string results, StringBuilder log, CancellationToken ct)
    {
        // Namespace-qualified and ending in ".", so a short helper name cannot match unrelated tests.
        var parts = classes.Select(c => "FullyQualifiedName~" + c + ".").ToList();
        var plain = IsDotnetTest(config.Commands.Test) ? config.Commands.Test.Trim() : "dotnet test";
        var batches = FilterBatches(parts, Math.Min(GateScopeSelector.MaxFilterLength, CommandLineLimit.MaxCommandLength - plain.Length - " --filter \"\"".Length));
        var succeeded = true;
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
                return (null, false);
            }

            if (!test.Succeeded && CommandLineLimit.Refused(test.Output))
            {
                log.AppendLine("== gate-basetests: the command line is too long for the shell, so the run was not possible");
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
