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
    /// for a repeated run a new one beside it (<see cref="RepeatSuffix"/>). <c>Environment</c>: the cause when that run failed from
    /// the environment, which a repeat does not rule out (ADR 0346). <paramref name="met"/> hears the cause of every command that failed
    /// so, also when the run that counts gives no result.
    /// </summary>
    private async Task<(bool? Succeeded, string Results, string? Environment)> RunClassesOnBaseAsync(IReadOnlyList<string> classes, string path, string results, Action<string> met, StringBuilder log, CancellationToken ct)
    {
        // A small run takes the extra slot and does not wait behind a full test step. A run there that proves nothing about the code
        // (BaseRunProof) is repeated in the normal queue and only the repeat counts (ADR 0290).
        if (classes.Count is > 0 and <= GateTestSlots.SmallRunMaxClasses)
        {
            return await GateTestSlots.RunSmallAsync<(bool?, string, string?)>(
                async slot =>
                {
                    if (slot != GateTestSlots.ExtraSlotName)
                    {
                        var repeat = results + RepeatSuffix;
                        var again = await RunClassesInSlotAsync(classes, path, repeat, false, met, log, ct).ConfigureAwait(false);
                        return ((again.Value, repeat, again.Environment), false);
                    }

                    try
                    {
                        var (value, refused, whyNot, environment) = await RunClassesInSlotAsync(classes, path, results, true, met, log, ct).ConfigureAwait(false);
                        if (whyNot is not null && !refused)
                        {
                            log.AppendLine($"== gate-basetests: the run in the extra test slot does not count: {whyNot}");
                            GateProgress.Current?.Note($"gate-basetests refused the run in the extra test slot: {whyNot}");
                        }

                        return ((value, results, environment), whyNot is not null && !refused);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        log.AppendLine($"== gate-basetests: the run in the extra test slot failed: {ex.Message}");
                        return ((null, results, null), true);
                    }
                },
                slot => TestSlotAsync("gate-basetests", ct, slot),
                text => GateProgress.Current?.Note($"gate-basetests {text}")).ConfigureAwait(false);
        }

        using var normal = await TestSlotAsync("gate-basetests", ct).ConfigureAwait(false);
        var run = await RunClassesInSlotAsync(classes, path, results, false, met, log, ct).ConfigureAwait(false);
        if (run.Environment is not { } cause)
        {
            return (run.Value, results, null);
        }

        NoteRepeat("gate-basetests", cause, log);
        var second = await RunClassesInSlotAsync(classes, path, results + RepeatSuffix, false, met, log, ct).ConfigureAwait(false);
        return (second.Value, results + RepeatSuffix, second.Environment);
    }

    /// <summary>The command that runs test classes on the base. It keeps the project's own filter, so the base run sees only what the branch run sees.</summary>
    private DotnetTestFilter BaseTestCommand => DotnetTestFilter.Read(IsDotnetTest(config.Commands.Test) ? config.Commands.Test : "dotnet test");

    /// <summary>
    /// One run of the classes. <c>Refused</c>: a command was not started because its line is too long. <c>WhyNot</c>: with
    /// <paramref name="prove"/>, the rule by which a command of the run proves nothing about the code, null when every one does
    /// (<see cref="BaseRunProof"/>). <c>Environment</c>: the cause when a command failed from the environment.
    /// </summary>
    private async Task<(bool? Value, bool Refused, string? WhyNot, string? Environment)> RunClassesInSlotAsync(IReadOnlyList<string> classes, string path, string results,
        bool prove, Action<string> met, StringBuilder log, CancellationToken ct)
    {
        // Namespace-qualified and ending in ".", so a short helper name cannot match unrelated tests.
        var parts = classes.Select(c => "FullyQualifiedName~" + c + ".").ToList();
        var own = BaseTestCommand;
        // The project's filter is in every command, so it takes its room in each.
        var room = CommandLineLimit.MaxCommandLength - own.With(string.Empty).Length;
        if (own.Filter is not null && parts.Any(p => p.Length > room))
        {
            log.AppendLine("== gate-basetests: the filter of commands.test leaves no room for a test class on a command line, so the run was not possible");
            return (null, true, null, null);
        }

        var batches = FilterBatches(parts, Math.Min(GateScopeSelector.MaxFilterLength - (own.Filter is null ? 0 : own.Filter.Length + "()&()".Length), room));
        var succeeded = true;
        string? whyNot = null;
        string? environment = null;
        for (var i = 0; i < batches.Count; i++)
        {
            var folder = batches.Count == 1 ? results : Path.Combine(results, $"b{i}");
            Directory.CreateDirectory(folder);
            var command = TrxTestCounts.WithTrxLogger(own.With(batches[i]), folder)!;
            log.AppendLine($"== gate-basetests: {command}");
            var test = await Tracked("gate-basetests", "test", command, () => Shell(command, path, ct), Outcome).ConfigureAwait(false);
            AppendLog(log, test);
            if (test.TimedOut)
            {
                log.AppendLine("== gate-basetests: the test run timed out on the base, so the run was not possible");
                return (null, false, "the run timed out", null);
            }

            if (!test.Succeeded && CommandLineLimit.Refused(test.Output))
            {
                log.AppendLine("== gate-basetests: the command line is too long for the shell, so the run was not possible");
                return (null, true, null, null);
            }

            succeeded &= test.Succeeded;
            whyNot ??= prove ? BaseRunProof.WhyNot(test, folder) : null;
            if (EnvironmentOf(test, folder) is { } cause)
            {
                met(cause);
                environment ??= cause;
            }
        }

        return (succeeded, false, whyNot, environment);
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
