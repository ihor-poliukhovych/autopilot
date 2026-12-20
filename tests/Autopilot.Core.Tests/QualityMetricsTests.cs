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

    // ----- the funnel by week (task 1069). Now is Sunday 6 Dec 2026, so the current week starts Monday 30 Nov. -----
    private static DateTimeOffset At(int month, int day, int hour = 12) => new(2026, month, day, hour, 0, 0, TimeSpan.Zero);

    private static FunnelRun Run(string task, DateTimeOffset start, string outcome = "published", string? gate = null, bool wouldMerge = false, bool? merged = null,
        DateTimeOffset? decided = null, string? message = null, bool limit = false, DateTimeOffset? finish = null) =>
        new(task, start, finish ?? start.AddHours(1), outcome, gate, wouldMerge, merged, decided, message, limit);

    private static FunnelWeek Week(QualityFunnel f, string monday) => f.Weeks.Single(w => w.Week == monday);

    [Fact]
    public void The_funnel_lists_the_current_week_and_the_weeks_before_it_newest_first_and_a_week_starts_on_Monday_UTC()
    {
        var f = QualityMetrics.Funnel(new FunnelInput(Now, [
            new FunnelTriage("1", "One", new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero), true),
            new FunnelTriage("2", "Two", new DateTimeOffset(2026, 11, 29, 23, 59, 0, TimeSpan.Zero), true),
        ], [], []), 4);

        Assert.Equal(["2026-11-30", "2026-11-23", "2026-11-16", "2026-11-09"], f.Weeks.Select(w => w.Week));
        Assert.Equal(["1"], Week(f, "2026-11-30").Triaged.TaskIds);
        Assert.Equal(["2"], Week(f, "2026-11-23").Triaged.TaskIds);
        Assert.Equal("Two", f.Titles["2"]);
        Assert.True(f.HasData);
        Assert.False(QualityMetrics.Funnel(new FunnelInput(Now, [], [], []), 8).HasData);
        Assert.Equal(8, QualityMetrics.Funnel(new FunnelInput(Now, [], [], []), 8).Weeks.Count);
    }

    [Fact]
    public void Triage_counts_and_the_agent_ready_share_are_null_not_zero_without_a_triaged_task()
    {
        var f = QualityMetrics.Funnel(new FunnelInput(Now, [
            new FunnelTriage("1", null, At(12, 1), true), new FunnelTriage("2", null, At(12, 2), false), new FunnelTriage("3", null, At(12, 3), true),
            new FunnelTriage("4", null, At(11, 25), false),
        ], [], []), 4);

        var week = Week(f, "2026-11-30");
        Assert.Equal(3, week.Triaged.Count);
        Assert.Equal(["3", "1"], week.AgentReady.TaskIds);
        Assert.Equal(2d / 3, week.AgentReadyShare);
        var other = Week(f, "2026-11-23");
        Assert.Equal(0, other.AgentReady.Count);
        Assert.Equal(0d, other.AgentReadyShare);
        Assert.Null(Week(f, "2026-11-16").AgentReadyShare);
        Assert.Null(Week(f, "2026-11-16").GatePassShare);
        Assert.Null(Week(f, "2026-11-16").MergeHoursMedian);
    }

    [Fact]
    public void The_first_run_skips_a_run_stopped_by_the_usage_limit_and_counts_in_the_week_it_started()
    {
        var f = QualityMetrics.Funnel(new FunnelInput(Now, [], [
            Run("1", At(11, 24), "failed", limit: true), // skipped: not the first run
            Run("1", At(12, 1), "published"),             // the first run, in the current week
            Run("2", At(11, 25), "failed", message: "boom"),
            Run("2", At(12, 2), "published"),             // a later run does not count
            Run("3", At(12, 3), "published"),
        ], []), 4);

        var week = Week(f, "2026-11-30");
        Assert.Equal(2, week.FirstRuns.Count);
        Assert.Equal(["3", "1"], week.FirstRunsPublished.TaskIds);
        Assert.Equal(1.0, week.FirstRunShare);
        var before = Week(f, "2026-11-23");
        Assert.Equal(["2"], before.FirstRuns.TaskIds);
        Assert.Equal(0, before.FirstRunsPublished.Count);
        Assert.Equal(0d, before.FirstRunShare);
    }

    [Fact]
    public void Agent_runs_per_task_give_the_median_and_the_worst_with_the_tasks_behind_them()
    {
        var calls = new List<FunnelCall>();
        foreach (var (task, n) in new[] { ("1", 2), ("2", 6), ("3", 4) })
            for (var i = 0; i < n; i++) calls.Add(new FunnelCall(task, At(12, 1, 8 + i)));
        var f = QualityMetrics.Funnel(new FunnelInput(Now, [], [], calls), 4);

        var week = Week(f, "2026-11-30");
        Assert.Equal(4, week.RunsPerTaskMedian!.Value);
        Assert.Equal(3, week.RunsPerTaskMedian.TaskIds.Count);
        Assert.Equal(6, week.RunsPerTaskWorst!.Value);
        Assert.Equal(["2"], week.RunsPerTaskWorst.TaskIds);
        Assert.Null(Week(f, "2026-11-23").RunsPerTaskMedian);
        Assert.Null(Week(f, "2026-11-23").RunsPerTaskWorst);
    }

    [Fact]
    public void The_gate_pass_rate_and_the_persons_agreement_are_shares_of_their_own_weeks()
    {
        var f = QualityMetrics.Funnel(new FunnelInput(Now, [], [
            Run("1", At(12, 1), "published", "passed", true, merged: true, decided: At(12, 2)),
            Run("2", At(12, 1), "rejected", "rejected", false, merged: true, decided: At(12, 3)),
            Run("3", At(12, 1), "published", "passed", true, merged: false, decided: At(11, 26)),
            Run("4", At(12, 1), "failed"),
        ], []), 4);

        var week = Week(f, "2026-11-30");
        Assert.Equal((2, 3), (week.GatePassed.Count, week.GateRuns.Count));
        Assert.Equal(2d / 3, week.GatePassShare);
        Assert.Equal((1, 2), (week.Agreed.Count, week.Decided.Count));
        Assert.Equal(0.5, week.AgreeShare);
        var earlier = Week(f, "2026-11-23");
        Assert.Equal(0d, earlier.AgreeShare);
        Assert.Null(earlier.GatePassShare);

        // Two runs of one task in one week: counts are runs, task ids stay distinct.
        var twice = Week(QualityMetrics.Funnel(new FunnelInput(Now, [], [
            Run("9", At(12, 1), "rejected", "rejected", false, merged: true, decided: At(12, 2)),
            Run("9", At(12, 2), "published", "passed", true, merged: true, decided: At(12, 3)),
        ], []), 4), "2026-11-30");
        Assert.Equal((1, 2), (twice.GatePassed.Count, twice.GateRuns.Count));
        Assert.Equal(0.5, twice.GatePassShare);
        Assert.Equal(["9"], twice.GateRuns.TaskIds);
        Assert.Equal((1, 2), (twice.Agreed.Count, twice.Decided.Count));
        Assert.Equal(0.5, twice.AgreeShare);
    }

    [Fact]
    public void Agent_ready_to_merged_skips_a_task_that_is_missing_not_agent_ready_or_triaged_after_the_merge()
    {
        var f = QualityMetrics.Funnel(new FunnelInput(Now,
        [
            new FunnelTriage("1", null, At(11, 30, 12), true),   // 24 h before the merge
            new FunnelTriage("2", null, At(11, 28, 12), true),   // 120 h
            new FunnelTriage("3", null, At(11, 28, 12), false),  // not agent-ready
            new FunnelTriage("5", null, At(12, 5, 12), true),    // triaged after the merge
        ],
        [
            Run("1", At(12, 1), merged: true, decided: At(12, 1, 12)),
            Run("2", At(12, 1), merged: true, decided: At(12, 3, 12)),
            Run("3", At(12, 1), merged: true, decided: At(12, 3, 12)),
            Run("4", At(12, 1), merged: true, decided: At(12, 3, 12)), // no record
            Run("5", At(12, 1), merged: true, decided: At(12, 3, 12)),
        ], []), 4);

        var week = Week(f, "2026-11-30");
        Assert.Equal(["2", "1"], week.MergeHoursMedian!.TaskIds);
        Assert.Equal(24 + (120 - 24) / 2d, week.MergeHoursMedian.Value);
        Assert.Equal(120, week.MergeHoursWorst!.Value);
        Assert.Equal(["2"], week.MergeHoursWorst.TaskIds);
    }

    [Fact]
    public void The_top_reasons_cover_the_window_normalise_digits_skip_the_usage_limit_and_break_ties_by_the_newest_run()
    {
        var runs = new List<FunnelRun>
        {
            Run("1", At(12, 1), "failed", message: "Build failed in 12 files\nstack trace"),
            Run("2", At(12, 2), "failed", message: "  Build failed in 7 files "),
            Run("3", At(11, 20), "rejected", message: "Gate rejected"),   // the same count, older
            Run("4", At(12, 3), "notready", message: "Not ready: 3 questions"), // the same count, newest
            Run("5", At(12, 3), "failed", message: "You hit your limit", limit: true),
            Run("6", At(12, 3, 10), "failed"),
            Run("7", At(12, 4), "published"),
            Run("8", At(9, 1), "failed", message: "outside the window"),
        };
        for (var i = 0; i < 12; i++) runs.Add(Run("x" + i, At(11, 10), "failed", message: "reason " + (char)('a' + i)));
        var f = QualityMetrics.Funnel(new FunnelInput(Now, [], runs, []), 4);

        Assert.Equal(10, f.Reasons.Count);
        Assert.Equal(new FunnelReason("Build failed in N files", 2, ["2", "1"]), f.Reasons[0], new ReasonComparer());
        Assert.Equal(["Not ready: N questions", "failed", "Gate rejected"], f.Reasons.Skip(1).Take(3).Select(r => r.Reason));
        Assert.DoesNotContain(f.Reasons, r => r.TaskIds.Contains("5") || r.TaskIds.Contains("7") || r.TaskIds.Contains("8"));
        Assert.Equal(120, QualityMetrics.FunnelReasonOf(Run("1", At(12, 1), "failed", message: new string('z', 300))).Length);
    }

    private sealed class ReasonComparer : IEqualityComparer<FunnelReason>
    {
        public bool Equals(FunnelReason? a, FunnelReason? b) => a!.Reason == b!.Reason && a.Count == b!.Count && a.TaskIds.SequenceEqual(b.TaskIds);

        public int GetHashCode(FunnelReason r) => r.Reason.GetHashCode();
    }
}
