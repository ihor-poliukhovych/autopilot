using System.Globalization;

namespace Autopilot.Core.Runs;

/// <summary>One number of a quality metric. <see cref="Value"/> is null when there is nothing to measure: shown as "not available", never 0.</summary>
public sealed record QualityValue(string Key, string Label, double? Value, string Unit);

/// <summary>One point of a trend: the Monday of a week and the count in it.</summary>
public sealed record QualityTrendPoint(string Week, int Count);

/// <summary>
/// One quality metric of the Insights panel: its definition, value(s), warning threshold and warn flag (task 678).
/// <see cref="Available"/> is false when there is no data. <see cref="Threshold"/> is null for a trend with no limit.
/// </summary>
public sealed record QualityMetric(
    string Id,
    string Title,
    string Definition,
    string? Threshold,
    bool Available,
    bool Warn,
    IReadOnlyList<QualityValue> Values,
    IReadOnlyList<QualityTrendPoint> Trend);

/// <summary>A task as the metrics see it. Facts that are not known are null.</summary>
public sealed record QualityTask(
    string TaskId,
    DateTimeOffset? MergedAt,
    bool HasReviewerResult,
    bool HasGateVerdict,
    int? ChangedLines,
    int? ChangedFiles,
    bool NearGateCap,
    bool Restarted,
    decimal? CostUsd);

/// <summary>A ready draft or an Inbox question; <see cref="AnsweredAt"/> is null while it waits for a person.</summary>
public sealed record QualityWait(DateTimeOffset ReadyAt, DateTimeOffset? AnsweredAt);

/// <summary>A decision of a person on a draft, with the verdict the gate gave it.</summary>
public sealed record QualityDecision(bool GatePassed, bool PersonMerged, DateTimeOffset? DecidedAt = null);

public sealed record QualityInput(
    IReadOnlyList<QualityTask> Tasks,
    IReadOnlyList<QualityWait> Waits,
    IReadOnlyList<QualityDecision> Decisions,
    DateTimeOffset Now);

/// <summary>A count and the distinct ids of the tasks it counts, newest activity first (task 1069).</summary>
public sealed record FunnelCount(int Count, IReadOnlyList<string> TaskIds);

/// <summary>A measured value (a count or hours) and the ids of the tasks it comes from.</summary>
public sealed record FunnelValue(double Value, IReadOnlyList<string> TaskIds);

/// <summary>One reason a run did not publish: its normalised text, the number of runs and the distinct tasks.</summary>
public sealed record FunnelReason(string Reason, int Count, IReadOnlyList<string> TaskIds);

/// <summary>
/// The numbers of one week (Monday UTC). A share or a value is null when there is nothing to measure: shown as "not
/// available", never 0.
/// </summary>
public sealed record FunnelWeek(
    string Week,
    FunnelCount Triaged,
    FunnelCount AgentReady,
    double? AgentReadyShare,
    FunnelCount FirstRuns,
    FunnelCount FirstRunsPublished,
    double? FirstRunShare,
    FunnelValue? RunsPerTaskMedian,
    FunnelValue? RunsPerTaskWorst,
    FunnelCount GateRuns,
    FunnelCount GatePassed,
    double? GatePassShare,
    FunnelCount Decided,
    FunnelCount Agreed,
    double? AgreeShare,
    FunnelValue? MergeHoursMedian,
    FunnelValue? MergeHoursWorst);

/// <summary>The funnel: the weeks newest first, the top reasons of the whole window and the titles of the tasks named.</summary>
public sealed record QualityFunnel(IReadOnlyList<FunnelWeek> Weeks, IReadOnlyList<FunnelReason> Reasons)
{
    /// <summary>False when the window holds no triaged task and no run.</summary>
    public bool HasData { get; init; }

    public IReadOnlyDictionary<string, string> Titles { get; init; } = new Dictionary<string, string>();
}

/// <summary>A stored triage record as the funnel sees it.</summary>
public sealed record FunnelTriage(string TaskId, string? Title, DateTimeOffset TriagedAt, bool AgentReady);

/// <summary>A stored run as the funnel sees it.</summary>
public sealed record FunnelRun(
    string TaskId,
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt,
    string Outcome,
    string? GateVerdict,
    bool WouldMerge,
    bool? PersonMerged,
    DateTimeOffset? DecidedAt,
    string? Message,
    bool StoppedByUsageLimit);

/// <summary>An agent call that counts: not the master, not a harness step, not skipped.</summary>
public sealed record FunnelCall(string TaskId, DateTimeOffset StartedAt);

public sealed record FunnelInput(DateTimeOffset Now, IReadOnlyList<FunnelTriage> Triage, IReadOnlyList<FunnelRun> Runs, IReadOnlyList<FunnelCall> Calls);

/// <summary>The seven speed and quality metrics with the definitions and warning thresholds of the research report (task 678).</summary>
public static class QualityMetrics
{
    public const int FunnelTopReasons = 10;
    public const int FunnelReasonLength = 120;

    /// <summary>The funnel of the current week and the <paramref name="weeks"/> - 1 before it, newest first (task 1069). Pure.</summary>
    public static QualityFunnel Funnel(FunnelInput input, int weeks)
    {
        ArgumentNullException.ThrowIfNull(input);
        weeks = Math.Max(1, weeks);
        var current = WeekStart(input.Now);
        var windowStart = current.AddDays(-7 * (weeks - 1));
        var windowEnd = current.AddDays(7);
        static bool In(DateTimeOffset at, DateTimeOffset from) => at >= from && at < from.AddDays(7);
        static FunnelCount Count(IEnumerable<(string Id, DateTimeOffset At)> items)
        {
            var ids = items.GroupBy(i => i.Id, StringComparer.Ordinal).Select(g => (Id: g.Key, At: g.Max(x => x.At)))
                .OrderByDescending(x => x.At).ThenBy(x => x.Id, StringComparer.Ordinal).Select(x => x.Id).ToList();
            return new FunnelCount(ids.Count, ids);
        }

        // Count is the number of runs (so "x of y" matches the share); TaskIds stays distinct.
        static FunnelCount OfRuns(IEnumerable<(string Id, DateTimeOffset At)> items)
        {
            var list = items.ToList();
            return new FunnelCount(list.Count, Count(list).TaskIds);
        }

        static double? Share(int part, int total) => total == 0 ? null : (double)part / total;
        static (FunnelValue? Median, FunnelValue? Worst) Spread(List<(string Id, double Value, DateTimeOffset At)> values)
        {
            if (values.Count == 0) return (null, null);
            var order = values.OrderByDescending(v => v.At).ThenBy(v => v.Id, StringComparer.Ordinal).ToList();
            var worstValue = values.Max(v => v.Value);
            var median = new FunnelValue(Median(values.Select(v => v.Value))!.Value, [.. order.Select(v => v.Id).Distinct(StringComparer.Ordinal)]);
            var worst = new FunnelValue(worstValue, [.. order.Where(v => v.Value == worstValue).Select(v => v.Id).Distinct(StringComparer.Ordinal)]);
            return (median, worst);
        }

        var firstRuns = input.Runs.Where(r => !r.StoppedByUsageLimit).GroupBy(r => r.TaskId, StringComparer.Ordinal)
            .Select(g => g.OrderBy(r => r.StartedAt).First()).ToList();
        var agentReady = input.Triage.Where(t => t.AgentReady).GroupBy(t => t.TaskId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(t => t.TriagedAt).First(), StringComparer.Ordinal);

        var result = new List<FunnelWeek>();
        for (var i = 0; i < weeks; i++)
        {
            var start = current.AddDays(-7 * i);
            var triaged = input.Triage.Where(t => In(t.TriagedAt, start)).ToList();
            var ready = triaged.Where(t => t.AgentReady).ToList();
            var first = firstRuns.Where(r => In(r.StartedAt, start)).ToList();
            var published = first.Where(r => IsPublished(r.Outcome)).ToList();
            var perTask = input.Calls.Where(c => In(c.StartedAt, start)).GroupBy(c => c.TaskId, StringComparer.Ordinal)
                .Select(g => (Id: g.Key, Value: (double)g.Count(), At: g.Max(c => c.StartedAt))).ToList();
            var (runsMedian, runsWorst) = Spread(perTask);
            var gated = input.Runs.Where(r => r.GateVerdict is not null && In(r.FinishedAt, start)).ToList();
            var passed = gated.Where(r => string.Equals(r.GateVerdict, "passed", StringComparison.OrdinalIgnoreCase)).ToList();
            var decided = input.Runs.Where(r => r.PersonMerged is not null && r.DecidedAt is { } d && In(d, start)).ToList();
            var agreed = decided.Where(r => r.WouldMerge == r.PersonMerged).ToList();
            var merges = new List<(string Id, double Value, DateTimeOffset At)>();
            foreach (var group in decided.Where(r => r.PersonMerged == true).GroupBy(r => r.TaskId, StringComparer.Ordinal))
            {
                var at = group.Max(r => r.DecidedAt!.Value);
                if (agentReady.TryGetValue(group.Key, out var t) && t.TriagedAt <= at) merges.Add((group.Key, (at - t.TriagedAt).TotalHours, at));
            }

            var (mergeMedian, mergeWorst) = Spread(merges);
            result.Add(new FunnelWeek(
                start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Count(triaged.Select(t => (t.TaskId, t.TriagedAt))),
                Count(ready.Select(t => (t.TaskId, t.TriagedAt))),
                Share(ready.Count, triaged.Count),
                OfRuns(first.Select(r => (r.TaskId, r.StartedAt))),
                OfRuns(published.Select(r => (r.TaskId, r.StartedAt))),
                Share(published.Count, first.Count),
                runsMedian, runsWorst,
                OfRuns(gated.Select(r => (r.TaskId, r.FinishedAt))),
                OfRuns(passed.Select(r => (r.TaskId, r.FinishedAt))),
                Share(passed.Count, gated.Count),
                OfRuns(decided.Select(r => (r.TaskId, r.DecidedAt!.Value))),
                OfRuns(agreed.Select(r => (r.TaskId, r.DecidedAt!.Value))),
                Share(agreed.Count, decided.Count),
                mergeMedian, mergeWorst));
        }

        var failed = input.Runs.Where(r => r.FinishedAt >= windowStart && r.FinishedAt < windowEnd && !IsPublished(r.Outcome) && !r.StoppedByUsageLimit)
            .GroupBy(r => FunnelReasonOf(r), StringComparer.Ordinal)
            .Select(g => (Reason: g.Key, Runs: g.Count(), Last: g.Max(r => r.FinishedAt), Ids: Count(g.Select(r => (r.TaskId, r.FinishedAt))).TaskIds))
            .OrderByDescending(g => g.Runs).ThenByDescending(g => g.Last).ThenBy(g => g.Reason, StringComparer.Ordinal)
            .Take(FunnelTopReasons).Select(g => new FunnelReason(g.Reason, g.Runs, g.Ids)).ToList();

        var hasData = input.Triage.Any(t => t.TriagedAt >= windowStart && t.TriagedAt < windowEnd)
            || input.Runs.Any(r => (r.StartedAt >= windowStart && r.StartedAt < windowEnd) || (r.FinishedAt >= windowStart && r.FinishedAt < windowEnd))
            || input.Calls.Any(c => c.StartedAt >= windowStart && c.StartedAt < windowEnd);
        var titles = input.Triage.Where(t => !string.IsNullOrWhiteSpace(t.Title)).GroupBy(t => t.TaskId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(t => t.TriagedAt).First().Title!, StringComparer.Ordinal);
        return new QualityFunnel(result, failed) { HasData = hasData, Titles = titles };
    }

    private static bool IsPublished(string outcome) => string.Equals(outcome, "published", StringComparison.OrdinalIgnoreCase);

    /// <summary>The first line of the message, trimmed, cut to 120 characters, digit runs as N; the outcome word without a message.</summary>
    public static string FunnelReasonOf(FunnelRun run)
    {
        var line = (run.Message ?? string.Empty).Split('\n')[0].Trim();
        if (line.Length == 0) return run.Outcome.ToLowerInvariant();
        if (line.Length > FunnelReasonLength) line = line[..FunnelReasonLength];
        return System.Text.RegularExpressions.Regex.Replace(line, "[0-9]+", "N");
    }

    public const double WaitMedianHoursLimit = 24;
    public const int WaitOpenLimit = 5;
    public const double DiffRiseLimit = 0.30;
    public const double NearCapShareLimit = 0.20;
    public const double RestartShareLimit = 0.30;
    public const double AgreementFloor = 0.90;
    public const double CostFactorLimit = 1.5;
    public const int BaselineDays = 28;

    public static IReadOnlyList<QualityMetric> Build(QualityInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return
        [
            MergedPerWeek(input),
            Waiting(input),
            DiffSize(input),
            Restarts(input),
            Agreement(input),
            MergesWithoutReview(input),
            Cost(input),
        ];
    }

    private static List<QualityTask> Merged(QualityInput input) => [.. input.Tasks.Where(t => t.MergedAt is not null)];

    private static QualityValue V(string key, string label, double? value, string unit) => new(key, label, value, unit);

    public static DateTimeOffset WeekStart(DateTimeOffset at)
    {
        var utc = at.UtcDateTime.Date;
        var back = ((int)utc.DayOfWeek + 6) % 7;
        return new DateTimeOffset(utc.AddDays(-back), TimeSpan.Zero);
    }

    private static QualityMetric MergedPerWeek(QualityInput input)
    {
        var merged = Merged(input);
        var trend = merged.GroupBy(t => WeekStart(t.MergedAt!.Value)).OrderBy(g => g.Key)
            .Select(g => new QualityTrendPoint(g.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), g.Count())).ToList();
        return new QualityMetric("merged-per-week", "Merged tasks per week",
            "Tasks whose draft was merged, by week. A trend only: it has no limit and never warns.",
            null, merged.Count > 0, false,
            [V("merged", "Merged in total", merged.Count == 0 ? null : merged.Count, "tasks")], trend);
    }

    private static QualityMetric Waiting(QualityInput input)
    {
        var answered = input.Waits.Where(w => w.AnsweredAt is not null)
            .Select(w => Math.Max(0, (w.AnsweredAt!.Value - w.ReadyAt).TotalHours)).ToList();
        var open = input.Waits.Count(w => w.AnsweredAt is null);
        var median = Median(answered);
        var p90 = Percentile(answered, 0.9);
        var warn = median > WaitMedianHoursLimit || open > WaitOpenLimit;
        return new QualityMetric("waiting-for-person", "Waiting for a person",
            "Time from a ready draft or an Inbox question to the person's answer: median and P90, plus the number open now.",
            $"Warns when the median is over {WaitMedianHoursLimit:0} h or more than {WaitOpenLimit} are open.",
            input.Waits.Count > 0, warn,
            [V("median", "Median", median, "h"), V("p90", "P90", p90, "h"), V("open", "Open now", open, "items")], []);
    }

    private static QualityMetric DiffSize(QualityInput input)
    {
        var merged = Merged(input).Where(t => t.ChangedLines is not null && t.ChangedFiles is not null).ToList();
        var lines = Median(merged.Select(t => (double)t.ChangedLines!.Value));
        var files = Median(merged.Select(t => (double)t.ChangedFiles!.Value));
        var windowStart = input.Now.AddDays(-7);
        var baselineStart = windowStart.AddDays(-BaselineDays);
        var recent = Median(merged.Where(t => t.MergedAt > windowStart).Select(t => (double)t.ChangedLines!.Value));
        var baseline = Median(merged.Where(t => t.MergedAt > baselineStart && t.MergedAt <= windowStart).Select(t => (double)t.ChangedLines!.Value));
        var risen = recent is { } r && baseline is { } b && b > 0 && r > b * (1 + DiffRiseLimit);
        double? nearShare = merged.Count == 0 ? null : (double)merged.Count(t => t.NearGateCap) / merged.Count;
        var warn = risen || nearShare > NearCapShareLimit;
        return new QualityMetric("diff-size", "Diff size",
            "Median changed lines and changed files per merged task, from the gate's facts.",
            $"Warns when the median lines rise more than {DiffRiseLimit:P0} over the {BaselineDays / 7}-week baseline, or more than {NearCapShareLimit:P0} of tasks are near the gate cap.",
            merged.Count > 0, warn,
            [V("lines", "Median lines", lines, "lines"), V("files", "Median files", files, "files"), V("nearCap", "Near the gate cap", nearShare is null ? null : nearShare * 100, "%")], []);
    }

    private static QualityMetric Restarts(QualityInput input)
    {
        double? share = input.Tasks.Count == 0 ? null : (double)input.Tasks.Count(t => t.Restarted) / input.Tasks.Count;
        return new QualityMetric("restarts", "Restarts",
            "Share of tasks with an attempt after the first, an implementer round 2 or a rollback.",
            $"Warns above {RestartShareLimit:P0}.",
            input.Tasks.Count > 0, share > RestartShareLimit,
            [V("share", "Restarted", share is null ? null : share * 100, "%")], []);
    }

    private static QualityMetric Agreement(QualityInput input)
    {
        var d = input.Decisions;
        double? share = d.Count == 0 ? null : (double)d.Count(x => x.GatePassed == x.PersonMerged) / d.Count;
        var passedRejected = d.Count(x => x.GatePassed && !x.PersonMerged);
        // A rise: more passed-but-rejected in the last 28 days than in the 28 days before them.
        var from = input.Now.AddDays(-BaselineDays);
        var recentPr = d.Count(x => x.GatePassed && !x.PersonMerged && x.DecidedAt > from);
        var earlierPr = d.Count(x => x.GatePassed && !x.PersonMerged && x.DecidedAt > from.AddDays(-BaselineDays) && x.DecidedAt <= from);
        var rose = recentPr > earlierPr;
        return new QualityMetric("person-agrees-with-gate", "Person agrees with gate",
            "Share of the person's decisions that match the gate's verdict. Gate passed but person rejected is shown as its own number.",
            $"Warns below {AgreementFloor:P0} or on any rise in passed-but-rejected.",
            d.Count > 0, share < AgreementFloor || rose,
            [V("share", "Agree", share is null ? null : share * 100, "%"), V("passedRejected", "Gate passed, person rejected", d.Count == 0 ? null : passedRejected, "decisions")], []);
    }

    private static QualityMetric MergesWithoutReview(QualityInput input)
    {
        var merged = Merged(input);
        var count = merged.Count(t => !t.HasReviewerResult || !t.HasGateVerdict);
        return new QualityMetric("merges-without-review", "Merges without review",
            "Merges with no reviewer result or no gate verdict.",
            "Warns on any value above 0.",
            merged.Count > 0, count > 0,
            [V("count", "Merges without review", merged.Count == 0 ? null : count, "merges")], []);
    }

    private static QualityMetric Cost(QualityInput input)
    {
        var merged = Merged(input).Where(t => t.CostUsd is not null).ToList();
        var recent = Median(merged.Where(t => t.MergedAt > input.Now.AddDays(-7)).Select(t => (double)t.CostUsd!.Value));
        var baseline = Median(merged.Where(t => t.MergedAt > input.Now.AddDays(-7 - BaselineDays) && t.MergedAt <= input.Now.AddDays(-7)).Select(t => (double)t.CostUsd!.Value));
        var warn = recent is { } r && baseline is { } b && b > 0 && r > b * CostFactorLimit;
        double? average = merged.Count == 0 ? null : merged.Average(t => (double)t.CostUsd!.Value);
        return new QualityMetric("cost-per-merged-task", "Cost per merged task",
            "Total cost of all attempts of a merged task, failed ones included. Approximate: it sums what the agents reported.",
            $"Warns above {CostFactorLimit:0.0}x the {BaselineDays / 7}-week median.",
            merged.Count > 0, warn,
            [V("median", "Median", Median(merged.Select(t => (double)t.CostUsd!.Value)), "usd"), V("average", "Average", average, "usd"), V("week", "Median this week", recent, "usd")], []);
    }

    public static double? Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        if (sorted.Count == 0) return null;
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    /// <summary>The nearest-rank percentile, or null for no values.</summary>
    public static double? Percentile(IEnumerable<double> values, double p)
    {
        var sorted = values.OrderBy(v => v).ToList();
        if (sorted.Count == 0) return null;
        var rank = (int)Math.Ceiling(p * sorted.Count);
        return sorted[Math.Clamp(rank, 1, sorted.Count) - 1];
    }
}
