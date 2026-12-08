using Autopilot.Core.Runs;

namespace Autopilot.Core.Tests;

public sealed class QualityMetricsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private static QualityTask Task(string id, DateTimeOffset? mergedAt = null, bool reviewer = true, bool gate = true, int? lines = null, int? files = null,
        bool near = false, bool restarted = false, decimal? cost = null) =>
        new(id, mergedAt, reviewer, gate, lines, files, near, restarted, cost);

    private static QualityInput Input(IEnumerable<QualityTask>? tasks = null, IEnumerable<QualityWait>? waits = null, IEnumerable<QualityDecision>? decisions = null) =>
        new([.. tasks ?? []], [.. waits ?? []], [.. decisions ?? []], Now);

    private static QualityMetric Get(QualityInput input, string id) => QualityMetrics.Build(input).Single(m => m.Id == id);

    private static double? Value(QualityMetric m, string key) => m.Values.Single(v => v.Key == key).Value;

    [Fact]
    public void There_are_seven_metrics_each_with_a_definition_and_no_lines_of_code_or_pull_requests_opened()
    {
        var all = QualityMetrics.Build(Input());
        Assert.Equal(
            ["merged-per-week", "waiting-for-person", "diff-size", "restarts", "person-agrees-with-gate", "merges-without-review", "cost-per-merged-task"],
            all.Select(m => m.Id));
        Assert.All(all, m => Assert.False(string.IsNullOrWhiteSpace(m.Definition)));
        Assert.DoesNotContain(all, m => m.Title.Contains("pull request", StringComparison.OrdinalIgnoreCase) || m.Title.Contains("lines of code", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void With_no_data_every_metric_is_not_available_and_does_not_warn_and_has_no_zero()
    {
        foreach (var m in QualityMetrics.Build(Input()))
        {
            Assert.False(m.Available, m.Id);
            Assert.False(m.Warn, m.Id);
            if (m.Id == "waiting-for-person") Assert.Null(Value(m, "median")); // the open count of an empty list is 0 but the metric is not available
            else Assert.All(m.Values, v => Assert.Null(v.Value));
        }
    }

    [Fact]
    public void Merged_tasks_are_counted_by_week_as_a_trend_and_never_warn()
    {
        var m = Get(Input([
            Task("1", Now.AddDays(-1)), Task("2", Now.AddDays(-2)), Task("3", Now.AddDays(-9)), Task("4"),
        ]), "merged-per-week");
        Assert.True(m.Available);
        Assert.False(m.Warn);
        Assert.Null(m.Threshold);
        Assert.Equal(3, Value(m, "merged"));
        Assert.Equal(2, m.Trend.Count);
        Assert.Equal(3, m.Trend.Sum(p => p.Count));
        Assert.Equal(m.Trend.Select(p => p.Week).OrderBy(w => w), m.Trend.Select(p => p.Week));
    }

    [Fact]
    public void Waiting_reports_median_p90_and_open_and_warns_over_24_hours_median()
    {
        var at = Now.AddDays(-10);
        QualityWait Wait(double hours) => new(at, at.AddHours(hours));
        var ok = Get(Input(waits: [Wait(24), Wait(24), Wait(100)]), "waiting-for-person");
        Assert.Equal(24, Value(ok, "median"));
        Assert.Equal(100, Value(ok, "p90"));
        Assert.Equal(0, Value(ok, "open"));
        Assert.False(ok.Warn);
        var warn = Get(Input(waits: [Wait(24.5), Wait(25), Wait(1)]), "waiting-for-person");
        Assert.Equal(24.5, Value(warn, "median"));
        Assert.True(warn.Warn);
    }

    [Fact]
    public void Waiting_warns_when_more_than_five_are_open_and_not_at_five()
    {
        List<QualityWait> Open(int n) => [.. Enumerable.Range(0, n).Select(_ => new QualityWait(Now.AddHours(-1), null))];
        var five = Get(Input(waits: Open(5)), "waiting-for-person");
        Assert.True(five.Available);
        Assert.Equal(5, Value(five, "open"));
        Assert.Null(Value(five, "median"));
        Assert.False(five.Warn);
        Assert.True(Get(Input(waits: Open(6)), "waiting-for-person").Warn);
    }

    [Fact]
    public void Diff_size_reports_median_lines_and_files_from_merged_tasks_only()
    {
        var m = Get(Input([
            Task("1", Now.AddDays(-20), lines: 10, files: 2), Task("2", Now.AddDays(-21), lines: 30, files: 4), Task("3", Now.AddDays(-22), lines: 20, files: 3),
            Task("4", lines: 9999, files: 99),
        ]), "diff-size");
        Assert.Equal(20, Value(m, "lines"));
        Assert.Equal(3, Value(m, "files"));
        Assert.False(m.Warn);
    }

    [Theory]
    [InlineData(130, false)]
    [InlineData(131, true)]
    public void Diff_size_warns_when_the_recent_median_is_more_than_30_percent_over_the_baseline(int recentLines, bool warn)
    {
        var m = Get(Input([
            Task("1", Now.AddDays(-10), lines: 100, files: 1), Task("2", Now.AddDays(-15), lines: 100, files: 1),
            Task("3", Now.AddDays(-2), lines: recentLines, files: 1),
        ]), "diff-size");
        Assert.Equal(warn, m.Warn);
    }

    [Theory]
    [InlineData(1, 5, false)]
    [InlineData(2, 5, true)]
    public void Diff_size_warns_when_more_than_20_percent_of_tasks_are_near_the_gate_cap(int near, int total, bool warn)
    {
        var tasks = Enumerable.Range(0, total).Select(i => Task(i.ToString(), Now.AddDays(-20 - i), lines: 10, files: 1, near: i < near));
        Assert.Equal(warn, Get(Input(tasks), "diff-size").Warn);
    }

    [Theory]
    [InlineData(3, 10, false)]
    [InlineData(4, 10, true)]
    public void Restarts_warn_above_30_percent(int restarted, int total, bool warn)
    {
        var m = Get(Input(Enumerable.Range(0, total).Select(i => Task(i.ToString(), restarted: i < restarted))), "restarts");
        Assert.Equal(restarted * 100.0 / total, Value(m, "share"));
        Assert.Equal(warn, m.Warn);
    }

    [Theory]
    [InlineData(9, 1, false)]
    [InlineData(8, 2, true)]
    public void Agreement_warns_below_90_percent(int agree, int disagree, bool warn)
    {
        var decisions = Enumerable.Range(0, agree).Select(_ => new QualityDecision(true, true))
            .Concat(Enumerable.Range(0, disagree).Select(_ => new QualityDecision(false, true)));
        var m = Get(Input(decisions: decisions), "person-agrees-with-gate");
        Assert.Equal(agree * 100.0 / (agree + disagree), Value(m, "share"));
        Assert.Equal(0, Value(m, "passedRejected"));
        Assert.Equal(warn, m.Warn);
    }

    [Fact]
    public void Agreement_shows_passed_but_rejected_apart_and_warns_when_it_rises()
    {
        QualityDecision Agree(int daysAgo) => new(true, true, Now.AddDays(-daysAgo));
        QualityDecision Rejected(int daysAgo) => new(true, false, Now.AddDays(-daysAgo));
        var agreeing = Enumerable.Range(1, 40).Select(i => Agree(i % 20));
        // one in the last 28 days, one in the 28 days before: no rise
        var same = Get(Input(decisions: agreeing.Append(Rejected(5)).Append(Rejected(40))), "person-agrees-with-gate");
        Assert.Equal(2, Value(same, "passedRejected"));
        Assert.False(same.Warn);
        var rise = Get(Input(decisions: agreeing.Append(Rejected(5)).Append(Rejected(6)).Append(Rejected(40))), "person-agrees-with-gate");
        Assert.Equal(3, Value(rise, "passedRejected"));
        Assert.True(rise.Warn);
    }

    [Fact]
    public void Merges_without_review_count_a_missing_reviewer_result_or_gate_verdict_and_warn_above_zero()
    {
        var clean = Get(Input([Task("1", Now.AddDays(-1)), Task("2", Now.AddDays(-2), reviewer: false)]), "merges-without-review");
        Assert.Equal(1, Value(clean, "count"));
        Assert.True(clean.Warn);
        var none = Get(Input([Task("1", Now.AddDays(-1)), Task("2", reviewer: false, gate: false)]), "merges-without-review");
        Assert.Equal(0, Value(none, "count"));
        Assert.True(none.Available);
        Assert.False(none.Warn);
        var noGate = Get(Input([Task("1", Now.AddDays(-1), gate: false)]), "merges-without-review");
        Assert.Equal(1, Value(noGate, "count"));
    }

    [Theory]
    [InlineData(1.5, false)]
    [InlineData(1.51, true)]
    public void Cost_warns_above_one_and_a_half_times_the_four_week_median(double recent, bool warn)
    {
        var m = Get(Input([
            Task("1", Now.AddDays(-10), cost: 2m), Task("2", Now.AddDays(-12), cost: 2m),
            Task("3", Now.AddDays(-1), cost: (decimal)(recent * 2)),
        ]), "cost-per-merged-task");
        Assert.Equal(warn, m.Warn);
    }

    [Fact]
    public void Cost_is_the_sum_of_the_task_s_costs_and_a_task_with_no_reported_cost_is_left_out()
    {
        var m = Get(Input([Task("1", Now.AddDays(-30), cost: 1m), Task("2", Now.AddDays(-31), cost: 3m), Task("3", Now.AddDays(-32))]), "cost-per-merged-task");
        Assert.Equal(2, Value(m, "median"));
        Assert.Equal(2, Value(m, "average"));
        Assert.False(m.Warn);
    }

    [Fact]
    public void Median_and_percentile()
    {
        Assert.Null(QualityMetrics.Median([]));
        Assert.Equal(2.5, QualityMetrics.Median([1, 2, 3, 4]));
        Assert.Equal(9, QualityMetrics.Percentile([1, 2, 3, 4, 5, 6, 7, 8, 9, 10], 0.9));
        Assert.Null(QualityMetrics.Percentile([], 0.9));
    }

    [Fact]
    public void The_usage_insights_carry_the_quality_list_and_the_usage_lines_are_unchanged()
    {
        var plain = UsageInsights.Build([]);
        Assert.Empty(plain.Quality);
        var with = plain with { Quality = QualityMetrics.Build(Input()) };
        Assert.Equal(7, with.Quality.Count);
        Assert.Equal(plain.Total, with.Total);
    }
}
