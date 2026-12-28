using System.Text;
using Autopilot.Core.Gate;
using Autopilot.Core.Process;

namespace Autopilot.Core.Facts;

public sealed partial class GateFactsCollector
{
    /// <summary>
    /// Runs the <c>gate.alwaysRunTests</c> entries right after the head build and before the full test step (ADR 0259). Returns
    /// the failing result so the caller stops the round there, or null when they pass, are not set, or cannot run as a separate
    /// stage (not plain <c>dotnet test</c>, <c>gate.testReport</c> set). A pass is not counted: the full run that follows
    /// includes the same tests, so the head count has them once. A failure that is only on tests a known base fails too does not
    /// stop the round (the merge gate warns about those, ADR 0130). The branch runs before the base, so the base is usually
    /// unknown here and the failure stops the round; the base run then covers the failed tests.
    /// </summary>
    private async Task<CheckoutRun?> RunAlwaysRunFirstAsync(string path, ProcessResult build, TestPlan? plan, string results, StringBuilder log, IReadOnlyList<string>? baseFailed, TestSlotHold slot, CancellationToken ct)
    {
        var entries = (config.Gate.AlwaysRunTests ?? []).Where(e => e is not null && !string.IsNullOrWhiteSpace(e.Project)).ToList();
        const string stage = "gate-head always-run";
        if (AlwaysRunSkipReason(entries.Count) is { } skipReason)
        {
            // One line in gate-progress.txt, so a log shows that the stage did not run and why (task 1188).
            GateProgress.Current?.Note($"{stage} stage skipped: {skipReason}");
            return null;
        }

        var projects = new List<string>();
        var filters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var project = entry.Project.Trim().Replace('\\', '/');
            if (!projects.Contains(project, StringComparer.OrdinalIgnoreCase))
            {
                projects.Add(project);
            }

            if (!string.IsNullOrWhiteSpace(entry.Filter))
            {
                filters[project] = filters.TryGetValue(project, out var other) ? $"({other})|({entry.Filter.Trim()})" : entry.Filter.Trim();
            }
        }

        log.AppendLine($"== {stage}: gate.alwaysRunTests before the full test step: {string.Join(", ", projects)}");
        var early = WithoutTooLongFilters(new TestPlan(true, projects, "gate.alwaysRunTests") { TestFilters = filters });
        if (early.TestFilters.Count < filters.Count)
        {
            log.AppendLine($"== {stage}: {early.Description}");
        }

        // A folder of its own, outside the full run's results: the full run counts every TRX file under its folder.
        var alwaysResults = results + "-always";
        CheckoutRun run;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        GateProgress.Current?.Note($"{stage} stage started: {string.Join(", ", projects)}");
        try
        {
            run = await RunAffectedAsync(path, stage, early, alwaysResults, build, log, slot, ct).ConfigureAwait(false);
        }
        finally
        {
            DeleteFolder(alwaysResults);
        }

        var minutes = (int)Math.Round(clock.Elapsed.TotalMinutes);
        if (run.TestsSucceeded)
        {
            GateProgress.Current?.Note($"{stage} stage ended: passed after {minutes} min");
            return null;
        }

        if (baseFailed is not null && run.Counts.FailedNames is { Count: > 0 } names && names.All(n => baseFailed.Contains(n, StringComparer.Ordinal)))
        {
            log.AppendLine($"== {stage}: failed only where the base is red, so the full test projects run as before");
            GateProgress.Current?.Note($"{stage} stage ended: failed only where the base is red, the full test projects run as before, after {minutes} min");
            return null;
        }

        log.AppendLine($"== {stage}: failed, so the full test projects are not started");
        GateProgress.Current?.Note($"{stage} stage ended: failed, the round stops here and the full test projects are not started, after {minutes} min");
        return run with { Plan = plan, EarlyStop = true };
    }

    /// <summary>Why the always-run stage cannot run as a separate stage, or null when it can.</summary>
    private string? AlwaysRunSkipReason(int entries)
    {
        if (entries == 0)
        {
            return "gate.alwaysRunTests is empty";
        }

        if (!IsDotnetTest(config.Commands.Test))
        {
            return "commands.test is not plain dotnet test";
        }

        return UsesHarnessTrx() ? null : "gate.testReport is set";
    }
}
