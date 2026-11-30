using Autopilot.Core.Pool;

namespace Autopilot.Core.Tests;

/// <summary>#525: percent done and an honest estimate of the finish, from the recent merge rate.</summary>
public sealed class PoolEstimateTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private static DateTimeOffset[] MergesEvery(int minutes, int count) =>
        [.. Enumerable.Range(0, count).Select(i => Now.AddMinutes(-minutes * i - 1))];

    private static PoolEstimateInput Input(int done = 10, int total = 40, int left = 20, DateTimeOffset[]? merges = null, int you = 0, int held = 0,
        DateTimeOffset? start = null, int used = 0, int? max = null, DateTimeOffset[]? runs = null) =>
        new(Now, start ?? Now.AddHours(-8), merges ?? [], done, total, left, you, held, used, max, runs ?? []);

    [Fact]
    public void Percent_is_merged_of_planned_rounded_down()
    {
        Assert.Equal(72, PoolEstimate.Compute(Input(done: 87, total: 120)).Percent);
        Assert.Equal(99, PoolEstimate.Compute(Input(done: 199, total: 200)).Percent);
        Assert.Equal(0, PoolEstimate.Compute(Input(done: 0, total: 0, left: 0)).Percent);
    }

    // Owner, 30 Nov: after a restart the run has no merges yet; the recent merges of earlier runs give the rate,
    // and a gap over 2 hours (the pool stood still, for example at night) is not counted as working time.
    [Fact]
    public void A_fresh_run_takes_the_rate_from_recent_merges_of_earlier_runs_without_idle_gaps()
    {
        DateTimeOffset[] history = [.. Enumerable.Range(0, 7).Select(i => Now.AddHours(-10).AddMinutes(-20 * i)), Now.AddMinutes(-30)];
        var e = PoolEstimate.Compute(Input(left: 9, merges: [], start: Now.AddMinutes(-40)) with { History = history });

        // Six 20-minute gaps kept (the 10-hour gap to the newest merge is idle): 3 an hour; 9 left: 3 hours.
        Assert.Equal(PoolEstimateStates.Estimate, e.State);
        Assert.Equal(3.0, e.PerHour);
        Assert.Equal(180, e.Minutes);
        Assert.Equal(Now.AddMinutes(180), e.FinishAt);
    }

    [Fact]
    public void Two_merges_in_three_hours_are_not_enough_data()
    {
        var e = PoolEstimate.Compute(Input(merges: MergesEvery(60, 2)));
        Assert.Equal(PoolEstimateStates.NotEnoughData, e.State);
        Assert.Null(e.Minutes);
    }

    [Fact]
    public void The_estimate_is_tasks_left_over_the_three_hour_rate()
    {
        // 6 merges in the last 3 hours: 2 per hour; 20 left: 10 hours.
        var e = PoolEstimate.Compute(Input(left: 20, merges: MergesEvery(30, 6)));
        Assert.Equal(PoolEstimateStates.Estimate, e.State);
        Assert.Equal(2.0, e.PerHour);
        Assert.Equal(600, e.Minutes);
        Assert.Equal(Now.AddMinutes(600), e.FinishAt);
    }

    [Fact]
    public void The_finish_time_is_whole_minutes_so_two_reads_a_second_apart_match()
    {
        var input = Input(left: 20, merges: MergesEvery(30, 6));
        var a = PoolEstimate.Compute(input with { Now = Now.AddSeconds(12) });
        var b = PoolEstimate.Compute(input with { Now = Now.AddSeconds(13) });
        Assert.Equal(a.FinishAt, b.FinishAt);
        Assert.Equal(0, a.FinishAt!.Value.Second);
    }

    [Fact]
    public void The_range_comes_from_the_one_and_six_hour_rates()
    {
        // Last hour: 4 merges (every 15 min); 3 h: 4; 6 h: 4 plus 8 older ones = 12.
        var merges = MergesEvery(15, 4).Concat(Enumerable.Range(0, 8).Select(i => Now.AddHours(-3.5).AddMinutes(-15 * i))).ToArray();
        var e = PoolEstimate.Compute(Input(left: 12, merges: merges));
        // 1 h: 4/h -> 180 min; 3 h: 4/3 per h -> 540 min; 6 h: 2/h -> 360 min.
        Assert.Equal(540, e.Minutes);
        Assert.Equal(180, e.LowMinutes);
        Assert.Equal(540, e.HighMinutes);
    }

    [Fact]
    public void The_windows_start_no_earlier_than_the_run()
    {
        // The run started 90 min ago and merged 3 tasks: 2 per hour, not 1.
        var e = PoolEstimate.Compute(Input(left: 4, merges: MergesEvery(20, 3), start: Now.AddMinutes(-90)));
        Assert.Equal(2.0, e.PerHour);
        Assert.Equal(120, e.Minutes);
    }

    [Fact]
    public void All_done_says_so()
    {
        var e = PoolEstimate.Compute(Input(done: 40, total: 40, left: 0, merges: MergesEvery(10, 5)));
        Assert.Equal(PoolEstimateStates.AllDone, e.State);
        Assert.Equal(100, e.Percent);
        Assert.Null(e.Minutes);
    }

    [Fact]
    public void Nothing_left_for_the_agent_when_the_rest_waits_for_a_person()
    {
        var e = PoolEstimate.Compute(Input(done: 30, total: 40, left: 0, you: 10, merges: MergesEvery(10, 5)));
        Assert.Equal(PoolEstimateStates.NothingLeft, e.State);
        Assert.Equal(10, e.WaitingForYou);
    }

    [Fact]
    public void Tasks_waiting_for_a_person_or_held_by_the_pool_stay_out_of_the_estimate()
    {
        var e = PoolEstimate.Compute(Input(left: 6, you: 12, held: 3, merges: MergesEvery(30, 6)));
        Assert.Equal(180, e.Minutes);
        Assert.Equal(6, e.Left);
        Assert.Equal(12, e.WaitingForYou);
        Assert.Equal(3, e.HeldByPool);
    }

    [Fact]
    public void The_budget_line_says_when_the_limit_is_reached_at_the_current_rate()
    {
        // 30 agent runs in the last 3 hours: 10 per hour; 1950 of 2000 used: 5 hours left.
        var runs = Enumerable.Range(0, 30).Select(i => Now.AddMinutes(-6 * i - 1)).ToArray();
        var b = PoolEstimate.Compute(Input(used: 1950, max: 2000, runs: runs)).Budget;
        Assert.Equal(1950, b.Used);
        Assert.Equal(2000, b.Max);
        Assert.Equal(10.0, b.PerHour);
        Assert.Equal(300, b.MinutesToLimit);
    }

    [Fact]
    public void No_budget_limit_or_no_runs_gives_no_time()
    {
        Assert.Null(PoolEstimate.Compute(Input(used: 5, max: null)).Budget.MinutesToLimit);
        Assert.Null(PoolEstimate.Compute(Input(used: 5, max: 100)).Budget.MinutesToLimit);
        Assert.Equal(0, PoolEstimate.Compute(Input(used: 100, max: 100)).Budget.MinutesToLimit);
    }
}
