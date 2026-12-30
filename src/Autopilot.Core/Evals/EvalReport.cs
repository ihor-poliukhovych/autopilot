using System.Globalization;
using System.Text;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Local;

using Autopilot.Core.Git;

namespace Autopilot.Core.Evals;

/// <summary>Writes <c>report.md</c> and <c>report.json</c> for an eval and prints a short summary.</summary>
public static class EvalReport
{
    public const string MarkdownFileName = "report.md";
    public const string JsonFileName = "report.json";

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary>Creates <c>&lt;project&gt;/.autopilot/out/evals/&lt;yyyyMMdd-HHmmss&gt;/</c> (with a suffix when it exists).</summary>
    public static string CreateOutputFolder(string projectRoot, DateTimeOffset now, string? dataFolder = null)
    {
        var parent = Path.Combine(ProjectPaths.OutFolder(projectRoot, dataFolder), "evals");
        var name = now.ToString("yyyyMMdd-HHmmss", Invariant);
        var folder = Path.Combine(parent, name);
        for (var i = 2; Directory.Exists(folder); i++)
        {
            folder = Path.Combine(parent, $"{name}-{i}");
        }

        Directory.CreateDirectory(folder);
        return folder;
    }

    public static async Task WriteAsync(EvalResult result, string folder, CancellationToken ct, EvalBaseline? baseline = null)
    {
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, MarkdownFileName), Markdown(result, baseline), ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(folder, JsonFileName), Json(result), ct).ConfigureAwait(false);
    }

    /// <summary>The "Baseline" section: per-case change, the holdout line and a warning when the case sets differ.</summary>
    public static string BaselineSection(EvalResult result, EvalBaseline baseline)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(baseline);
        var text = new StringBuilder();
        var old = baseline.Cases.GroupBy(c => c.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var shared = result.Cases.Where(c => old.ContainsKey(c.Case.Id)).ToList();
        var missing = baseline.Cases.Where(b => !result.Cases.Any(c => string.Equals(c.Case.Id, b.Id, StringComparison.OrdinalIgnoreCase))).Select(b => b.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var extra = result.Cases.Where(c => !old.ContainsKey(c.Case.Id)).Select(c => c.Case.Id).ToList();

        text.AppendLine("## Baseline");
        text.AppendLine();
        if (shared.Count == 0)
        {
            text.AppendLine("No case is in both reports.");
        }
        else
        {
            text.AppendLine("| Case | Split | Baseline | Now | Change |");
            text.AppendLine("|---|---|---|---|---|");
            foreach (var c in shared)
            {
                var before = Rounded(old[c.Case.Id].PassRate);
                var now = Rounded(c.PassRate);
                var change = before is { } b && now is { } n ? SignedPoints(n - b) : "-";
                text.AppendLine($"| {c.Case.Id} | {c.Case.Split} | {Percent(before)} | {Percent(now)} | {change} |");
            }
        }

        text.AppendLine();
        var holdout = shared.Where(c => c.Case.Split == EvalCaseLoader.HoldoutSplit && Rounded(old[c.Case.Id].PassRate) is not null && Rounded(c.PassRate) is not null).ToList();
        double? holdoutBefore = holdout.Count == 0 ? null : Math.Round(holdout.Average(c => Rounded(old[c.Case.Id].PassRate)!.Value), 3);
        double? holdoutNow = holdout.Count == 0 ? null : Math.Round(holdout.Average(c => Rounded(c.PassRate)!.Value), 3);
        text.AppendLine($"Holdout pass@1 over the {holdout.Count} shared holdout case(s): baseline {Percent(holdoutBefore)}, now {Percent(holdoutNow)}.");
        text.AppendLine();
        text.AppendLine(holdoutBefore is { } hb && holdoutNow is { } hn && hn > hb ? "Holdout: better than baseline" : "Holdout: not better than baseline");
        text.AppendLine();

        if (missing.Count > 0 || extra.Count > 0)
        {
            text.AppendLine("**Warning:** the case sets differ. Only cases in both reports are compared.");
            text.AppendLine();
            if (missing.Count > 0)
            {
                text.AppendLine($"- In the baseline but missing from this run: {string.Join(", ", missing)}");
            }

            if (extra.Count > 0)
            {
                text.AppendLine($"- In this run but not in the baseline: {string.Join(", ", extra)}");
            }

            text.AppendLine();
        }

        return text.ToString();
    }

    public static string Markdown(EvalResult result, EvalBaseline? baseline = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        var n = result.RunsPerCase;
        var text = new StringBuilder();
        text.AppendLine("# Eval report");
        text.AppendLine();
        text.AppendLine($"- Date: {result.StartedAt.ToString("yyyy-MM-dd HH:mm", Invariant)} (UTC{result.StartedAt.ToString("zzz", Invariant)})");
        text.AppendLine($"- Tool version: {result.ToolVersion}");
        text.AppendLine($"- Snapshot: `{CommitId.Short(result.SnapshotHash, 12)}` (SHA-256 of {Count(result.SnapshotFiles)} files from {result.SnapshotSource}{(result.SnapshotCommit.Length > 0 ? $", commit `{CommitId.Short(result.SnapshotCommit, 12)}`" : string.Empty)})");
        foreach (var baseSnapshot in result.BaseSnapshots)
        {
            text.AppendLine($"- Base snapshot `{baseSnapshot.BaseCommit}`: `{CommitId.Short(baseSnapshot.Hash, 12)}` (SHA-256 of {Count(baseSnapshot.Files)} files from {baseSnapshot.Source})");
        }

        text.AppendLine($"- Models: {string.Join(", ", result.Models.Select(m => $"{m.Key} `{m.Value}`"))}");
        text.AppendLine($"- Runs per case: {n}");
        text.AppendLine($"- Wall time: {Duration(result.WallTime)}");
        if (result.StoppedEarly is not null)
        {
            text.AppendLine();
            text.AppendLine($"**Stopped early** because of an infrastructure error, so some runs did not happen: {result.StoppedEarly}");
        }

        text.AppendLine();
        text.AppendLine("## Summary");
        text.AppendLine();
        text.AppendLine($"| Case | Passes | Pass rate | pass^{n} | Mean turns | Mean output tokens | Mean time |");
        text.AppendLine("|---|---|---|---|---|---|---|");
        foreach (var c in result.Cases)
        {
            text.AppendLine($"| {c.Case.Id} | {c.Passes}/{c.PlannedRuns}{NotGraded(c)} | {Percent(c.PassRate)} | {YesNo(c.PassAll)} | {Number(c.MeanTurns, 1)} | {Number(c.MeanOutputTokens, 0)} | {Seconds(c.MeanWallSeconds)} |");
        }

        text.AppendLine();
        text.AppendLine("## Totals");
        text.AppendLine();
        var usage = result.TotalUsage;
        text.AppendLine("| Measure | Value |");
        text.AppendLine("|---|---|");
        text.AppendLine($"| pass@1 (mean pass rate over cases) | {Percent(result.PassAt1)} |");
        if (result.Noise is { } noise)
        {
            text.AppendLine($"| pass@1 noise band ({Percent(EvalNoiseBand.Confidence)}) | {Percent(noise.Low)} to {Percent(noise.High)} over {Count(noise.Runs)} graded runs |");
            text.AppendLine($"| Runs needed for plus or minus 10 points | {Count(noise.RunsNeededForTenPoints)} ({Count(result.Cases.Count)} cases with {Count(RunsPerCaseFor(noise, result.Cases.Count))} runs each) |");
        }

        text.AppendLine($"| pass@1 tune cases | {Percent(result.TunePassAt1)} |");
        text.AppendLine($"| pass@1 holdout cases | {Percent(result.HoldoutPassAt1)} |");
        text.AppendLine($"| pass^{n} over cases | {result.CasesAllPassed} of {result.Cases.Count} cases ({Percent(result.PassAllRate)}) |");
        text.AppendLine($"| Runs | {Count(result.TotalRuns)} |");
        text.AppendLine($"| Turns | {Count(result.TotalTurns)} |");
        text.AppendLine($"| Input tokens | {Count(usage.InputTokens)} |");
        text.AppendLine($"| Output tokens | {Count(usage.OutputTokens)} |");
        text.AppendLine($"| Cache read tokens | {Count(usage.CacheReadInputTokens)} |");
        text.AppendLine($"| Cache write tokens | {Count(usage.CacheCreationInputTokens)} |");
        text.AppendLine();

        text.AppendLine("## Mean tokens per run");
        text.AppendLine();
        text.AppendLine("| Case | Input | Output | Cache read | Cache write |");
        text.AppendLine("|---|---|---|---|---|");
        foreach (var c in result.Cases)
        {
            text.AppendLine($"| {c.Case.Id} | {Number(c.MeanInputTokens, 0)} | {Number(c.MeanOutputTokens, 0)} | {Number(c.MeanCacheReadTokens, 0)} | {Number(c.MeanCacheWriteTokens, 0)} |");
        }

        text.AppendLine();
        text.AppendLine("## Failures");
        text.AppendLine();
        var failures = result.Cases.SelectMany(c => c.Runs.Where(r => !r.Passed).Select(r => (Case: c, Run: r))).ToList();
        if (failures.Count == 0)
        {
            text.AppendLine("None.");
        }

        foreach (var (c, run) in failures)
        {
            text.AppendLine($"### {c.Case.Id}, run {run.Run}");
            text.AppendLine();
            text.AppendLine($"Expected triage {(c.Case.Expect.Triage is { } t ? TriageStore.Label(t) : "any")} and {string.Join(" or ", c.Case.Expect.Outcomes.Select(EvalCaseLoader.OutcomeName))}; got triage {run.TriageLabel ?? "none"} and {EvalCaseLoader.OutcomeName(run.Outcome)}.");
            text.AppendLine();
            foreach (var reason in run.Reasons)
            {
                text.AppendLine($"- {reason}");
            }

            text.AppendLine();
            text.AppendLine($"Agent logs and gate files: `{c.Case.Id}/run-{run.Run}/` next to this report.");
            text.AppendLine();
        }

        var notRun = result.Cases.Where(c => c.Runs.Count < c.PlannedRuns).ToList();
        if (notRun.Count > 0)
        {
            text.AppendLine("## Not run");
            text.AppendLine();
            foreach (var c in notRun)
            {
                text.AppendLine($"- {c.Case.Id}: {c.Runs.Count} of {c.PlannedRuns} runs happened before the eval stopped.");
            }

            text.AppendLine();
        }

        if (baseline is not null)
        {
            text.Append(BaselineSection(result, baseline));
        }

        return text.ToString();
    }

    public static string Json(EvalResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var report = new
        {
            date = result.StartedAt,
            toolVersion = result.ToolVersion,
            snapshot = new { hash = result.SnapshotHash, source = result.SnapshotSource, files = result.SnapshotFiles, commit = result.SnapshotCommit },
            baseSnapshots = result.BaseSnapshots.Select(b => new { baseCommit = b.BaseCommit, source = b.Source, hash = b.Hash, files = b.Files }).ToList(),
            models = result.Models,
            runsPerCase = result.RunsPerCase,
            wallSeconds = Round(result.WallTime.TotalSeconds),
            stoppedEarly = result.StoppedEarly,
            totals = new
            {
                cases = result.Cases.Count,
                runs = result.TotalRuns,
                passAt1 = Round(result.PassAt1),
                tunePassAt1 = Round(result.TunePassAt1),
                holdoutPassAt1 = Round(result.HoldoutPassAt1),
                passAt1Noise = result.Noise is { } noise ? new
                {
                    confidence = EvalNoiseBand.Confidence,
                    runs = noise.Runs,
                    passes = noise.Passes,
                    low = Round(noise.Low),
                    high = Round(noise.High),
                    runsNeededForTenPoints = noise.RunsNeededForTenPoints,
                } : null,
                passAll = Round(result.PassAllRate),
                casesAllPassed = result.CasesAllPassed,
                turns = result.TotalTurns,
                usage = result.TotalUsage,
            },
            cases = result.Cases.Select(c => new
            {
                id = c.Case.Id,
                workItem = c.Case.WorkItem,
                split = c.Case.Split,
                description = c.Case.Description,
                expect = new
                {
                    triage = c.Case.Expect.Triage is { } t ? TriageStore.Label(t) : "any",
                    outcome = c.Case.Expect.Outcomes.Select(EvalCaseLoader.OutcomeName).ToList(),
                    heldForPerson = c.Case.Expect.HeldForPerson,
                },
                plannedRuns = c.PlannedRuns,
                gradedRuns = c.GradedRuns.Count,
                passes = c.Passes,
                passRate = Round(c.PassRate),
                passAll = c.PassAll,
                meanTurns = Round(c.MeanTurns),
                meanUsage = new
                {
                    inputTokens = Round(c.MeanInputTokens),
                    outputTokens = Round(c.MeanOutputTokens),
                    cacheReadInputTokens = Round(c.MeanCacheReadTokens),
                    cacheCreationInputTokens = Round(c.MeanCacheWriteTokens),
                },
                meanWallSeconds = Round(c.MeanWallSeconds),
                runs = c.Runs.Select(r => new
                {
                    run = r.Run,
                    passed = r.Passed,
                    triage = r.TriageLabel,
                    outcome = EvalCaseLoader.OutcomeName(r.Outcome),
                    reasons = r.Reasons,
                    message = r.Message,
                    hiddenTestsPassed = r.HiddenTestsPassed,
                    heldForPerson = r.HeldForPerson,
                    turns = r.Turns,
                    usage = r.Usage,
                    usageByRole = r.UsageByRole.Select(u => new { role = u.Role, agentRuns = u.AgentRuns, turns = u.Turns, usage = u.Usage, models = u.Models }),
                    wallSeconds = Round(r.WallTime.TotalSeconds),
                    infrastructureError = r.InfrastructureError,
                    keptFolder = r.KeptFolder,
                }),
            }),
        };
        return JsonSerializer.Serialize(report, ConfigLoader.JsonOptions);
    }

    /// <summary>A few lines for the console.</summary>
    public static string ConsoleSummary(EvalResult result, string folder)
    {
        ArgumentNullException.ThrowIfNull(result);
        var n = result.RunsPerCase;
        var width = result.Cases.Select(c => c.Case.Id.Length).DefaultIfEmpty(4).Max();
        var text = new StringBuilder();
        text.AppendLine();
        text.AppendLine($"Eval: {result.Cases.Count} case(s), {n} run(s) each, snapshot {CommitId.Short(result.SnapshotHash, 12)}");
        foreach (var c in result.Cases)
        {
            text.AppendLine($"  {c.Case.Id.PadRight(width)}  {c.Passes}/{c.PlannedRuns}  {Percent(c.PassRate),4}  pass^{n} {YesNo(c.PassAll)}");
        }

        text.AppendLine($"pass@1 {Percent(result.PassAt1)}, pass^{n} {result.CasesAllPassed} of {result.Cases.Count} case(s), {Count(result.TotalTurns)} turns, {Count(result.TotalUsage.OutputTokens)} output tokens, {Duration(result.WallTime)}.");
        if (result.Noise is { } band)
        {
            text.AppendLine($"pass@1 noise band {Percent(band.Low)} to {Percent(band.High)} ({Percent(EvalNoiseBand.Confidence)}, {Count(band.Runs)} graded runs); {Count(band.RunsNeededForTenPoints)} runs for plus or minus 10 points.");
        }

        if (result.StoppedEarly is not null)
        {
            text.AppendLine($"Stopped early: {result.StoppedEarly}");
        }

        text.AppendLine($"Report: {Path.Combine(folder, MarkdownFileName)}");
        return text.ToString();
    }

    /// <summary>"4.2 s", "42 s", "3 min 05 s", "1 h 02 min".</summary>
    public static string Duration(TimeSpan time)
    {
        if (time.TotalSeconds < 10)
        {
            return time.TotalSeconds.ToString("0.0", Invariant) + " s";
        }

        if (time.TotalSeconds < 60)
        {
            return Math.Round(time.TotalSeconds).ToString("0", Invariant) + " s";
        }

        var rounded = TimeSpan.FromSeconds(Math.Round(time.TotalSeconds));
        return rounded.TotalHours < 1
            ? $"{(int)rounded.TotalMinutes} min {rounded.Seconds:00} s"
            : $"{(int)rounded.TotalHours} h {rounded.Minutes:00} min";
    }

    public static string Percent(double? value) =>
        value is { } v ? Math.Round(v * 100).ToString("0", Invariant) + "%" : "-";

    // The runs needed in total, shared over the cases (rounded up), so a person can pass it to --runs.
    private static int RunsPerCaseFor(EvalNoiseBand noise, int cases) =>
        cases <= 0 ? noise.RunsNeededForTenPoints : (int)Math.Ceiling((double)noise.RunsNeededForTenPoints / cases);

    private static string Seconds(double? seconds) => seconds is { } s ? Duration(TimeSpan.FromSeconds(s)) : "-";

    private static string Number(double? value, int decimals) =>
        value is { } v ? v.ToString(decimals == 0 ? "N0" : "N" + decimals.ToString(Invariant), Invariant) : "-";

    private static string Count(long value) => value.ToString("N0", Invariant);

    private static string YesNo(bool? value) => value switch
    {
        true => "yes",
        false => "no",
        null => "unknown",
    };

    private static string NotGraded(EvalCaseResult c)
    {
        var missing = c.PlannedRuns - c.GradedRuns.Count;
        return missing > 0 ? $" ({missing} not graded)" : string.Empty;
    }


    // report.json keeps three decimals, so both sides are compared at that precision.
    private static double? Rounded(double? value) => value is { } v ? Math.Round(v, 3) : null;

    private static string SignedPoints(double change)
    {
        var points = Math.Round(change * 100);
        return points > 0 ? $"+{points.ToString("0", Invariant)} points" : points < 0 ? $"{points.ToString("0", Invariant)} points" : "no change";
    }

    private static double? Round(double? value) => value is { } v ? Math.Round(v, 3) : null;
}
