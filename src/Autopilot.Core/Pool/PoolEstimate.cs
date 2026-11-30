namespace Autopilot.Core.Pool;

/// <summary>The states of <see cref="PoolEstimate"/>.</summary>
public static class PoolEstimateStates
{
    /// <summary>Enough merges in the last 3 hours: Minutes, FinishAt and the range are set.</summary>
    public const string Estimate = "estimate";

    /// <summary>Fewer than 3 merges in the last 3 hours of this run.</summary>
    public const string NotEnoughData = "not-enough-data";

    /// <summary>Every planned task is merged.</summary>
    public const string AllDone = "all-done";

    /// <summary>Nothing is left for the agent; what is left waits for a person or is held by the pool.</summary>
    public const string NothingLeft = "nothing-left";
}

/// <param name="Now">The time of the estimate.</param>
/// <param name="RunStart">When the latest pool run started; the rate windows start no earlier.</param>
/// <param name="Merges">When the tasks of this run merged.</param>
/// <param name="Done">Tasks merged (all-time, the bar's number).</param>
/// <param name="Total">Tasks in the run plan (done plus what is left, the bar's total).</param>
/// <param name="Left">Tasks the agent still works through: running and queued, without those below.</param>
/// <param name="WaitingForYou">Tasks that wait for a person; not in the estimate.</param>
/// <param name="HeldByPool">Tasks the pool holds (decision limit, pause); not in the estimate.</param>
/// <param name="AgentRunsUsed">Agent runs in the last 24 hours, the number the budget counts.</param>
/// <param name="AgentRunsMax">The run budget (most agent runs per day), or null for none.</param>
/// <param name="AgentRuns">When the recent agent runs started.</param>
public sealed record PoolEstimateInput(
    DateTimeOffset Now,
    DateTimeOffset? RunStart,
    IReadOnlyList<DateTimeOffset> Merges,
    int Done,
    int Total,
    int Left,
    int WaitingForYou,
    int HeldByPool,
    int AgentRunsUsed,
    int? AgentRunsMax,
    IReadOnlyList<DateTimeOffset> AgentRuns)
{
    /// <summary>
    /// When recent tasks merged into the integration branch, earlier runs included: the rate when this run has too few
    /// merges yet (for example right after a restart).
    /// </summary>
    public IReadOnlyList<DateTimeOffset> History { get; init; } = [];
}

/// <summary>The budget line: agent runs used of the budget and when the budget is reached at the current rate.</summary>
public sealed record PoolBudgetEstimate(int Used, int? Max, double PerHour, int? MinutesToLimit);

/// <summary>
/// Percent done and the finish estimate of a pool (#525). Percent = merged of planned. The estimate divides the tasks
/// left by the merge rate of the last 3 hours of this run (at least 3 merges), with a range from the 1 hour and 6 hour
/// rates. With fewer merges in this run (a restart) the rate comes from the gaps between the latest merges of earlier
/// runs, idle gaps left out. Tasks waiting for a person or held by the pool are left out and counted apart. Pure: no I/O.
/// </summary>
public sealed record PoolEstimate(
    int Percent,
    string State,
    double? PerHour,
    int? Minutes,
    DateTimeOffset? FinishAt,
    int? LowMinutes,
    int? HighMinutes,
    int Left,
    int WaitingForYou,
    int HeldByPool,
    PoolBudgetEstimate Budget)
{
    /// <summary>The fewest merges in the 3 hour window that give an estimate.</summary>
    public const int MinMerges = 3;

    public static PoolEstimate Compute(PoolEstimateInput input)
    {
        var percent = input.Total <= 0 ? 0 : (int)Math.Floor(100.0 * Math.Min(input.Done, input.Total) / input.Total);
        var budget = BudgetOf(input);
        PoolEstimate Plain(string state, double? perHour = null) =>
            new(percent, state, perHour, null, null, null, null, input.Left, input.WaitingForYou, input.HeldByPool, budget);

        if (input.Left <= 0)
        {
            return Plain(input.WaitingForYou + input.HeldByPool == 0 && input.Done >= input.Total ? PoolEstimateStates.AllDone : PoolEstimateStates.NothingLeft);
        }

        var (count, perHour) = Rate(input, 3);
        if (count < MinMerges)
        {
            if (HistoryRate(input.History) is not { } recent)
            {
                return Plain(PoolEstimateStates.NotEnoughData, count > 0 ? Math.Round(perHour, 2) : null);
            }

            var fromHistory = MinutesFor(input.Left, recent)!.Value;
            return new(percent, PoolEstimateStates.Estimate, Math.Round(recent, 2), fromHistory, WholeMinute(input.Now).AddMinutes(fromHistory),
                fromHistory, fromHistory, input.Left, input.WaitingForYou, input.HeldByPool, budget);
        }

        var minutes = MinutesFor(input.Left, perHour)!.Value;
        int low = minutes, high = minutes;
        foreach (var hours in new[] { 1, 6 })
        {
            if (MinutesFor(input.Left, Rate(input, hours).PerHour) is { } other)
            {
                low = Math.Min(low, other);
                high = Math.Max(high, other);
            }
        }

        return new(percent, PoolEstimateStates.Estimate, Math.Round(perHour, 2), minutes, WholeMinute(input.Now).AddMinutes(minutes), low, high,
            input.Left, input.WaitingForYou, input.HeldByPool, budget);
    }

    /// <summary>The longest gap between two merges that still counts as working time; a longer one is the pool standing still.</summary>
    public static readonly TimeSpan IdleGap = TimeSpan.FromHours(2);

    /// <summary>How many of the latest merges the history rate looks at.</summary>
    public const int HistoryMerges = 20;

    /// <summary>
    /// Merges an hour from the gaps between the latest merges, leaving out gaps over <see cref="IdleGap"/> (night,
    /// pause, usage limit). Null with fewer than <see cref="MinMerges"/> gaps kept.
    /// </summary>
    private static double? HistoryRate(IReadOnlyList<DateTimeOffset> history)
    {
        var times = history.Order().TakeLast(HistoryMerges + 1).ToList();
        var gaps = times.Zip(times.Skip(1), (a, b) => b - a).Where(g => g > TimeSpan.Zero && g <= IdleGap).ToList();
        if (gaps.Count < MinMerges)
        {
            return null;
        }

        return gaps.Count / gaps.Sum(g => g.TotalHours);
    }

    // FinishAt is whole minutes, so the status reads the same between two reads a second apart (the page redraws only on change).
    private static DateTimeOffset WholeMinute(DateTimeOffset now) => new(now.Ticks - (now.Ticks % TimeSpan.TicksPerMinute), now.Offset);

    private static (int Count, double PerHour) Rate(PoolEstimateInput input, int hours)
    {
        var from = input.Now.AddHours(-hours);
        if (input.RunStart is { } start && start > from)
        {
            from = start;
        }

        var span = (input.Now - from).TotalHours;
        var count = input.Merges.Count(m => m > from && m <= input.Now);
        return (count, span <= 0 ? 0 : count / span);
    }

    private static int? MinutesFor(int left, double perHour) =>
        perHour <= 0 ? null : (int)Math.Ceiling(Math.Round(left / perHour * 60, 6));

    private static PoolBudgetEstimate BudgetOf(PoolEstimateInput input)
    {
        var from = input.Now.AddHours(-3);
        var perHour = input.AgentRuns.Count(r => r > from && r <= input.Now) / 3.0;
        int? toLimit = input.AgentRunsMax is not { } max ? null
            : input.AgentRunsUsed >= max ? 0
            : perHour > 0 ? (int)Math.Ceiling(Math.Round((max - input.AgentRunsUsed) / perHour * 60, 6))
            : null;
        return new(input.AgentRunsUsed, input.AgentRunsMax, Math.Round(perHour, 2), toLimit);
    }
}
