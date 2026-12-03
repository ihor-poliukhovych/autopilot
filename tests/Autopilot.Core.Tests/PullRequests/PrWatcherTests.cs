using Autopilot.Core.Config;
using Autopilot.Core.PullRequests;
using Autopilot.TestSupport;

namespace Autopilot.Core.Tests.PullRequests;

public sealed class PrWatcherTests
{
    private static readonly PrRef Pr = new("repo", 7);
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 8, 0, 0, TimeSpan.Zero);

    private sealed class FakeTracker : IPrTracker, IPrWatchSpend
    {
        public PrSnapshot Snapshot { get; set; } = new(PrState.Open, [], [], []);
        public List<PrNotice> Notices { get; } = [];
        public int Reads { get; private set; }
        public decimal Spent { get; set; }

        public Task<PrSnapshot> GetSnapshotAsync(PrRef pr, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(Snapshot);
        }

        public Task NotifyAsync(PrRef pr, PrNotice notice, CancellationToken ct)
        {
            Notices.Add(notice);
            return Task.CompletedTask;
        }

        public decimal SpentUsd(PrRef pr) => Spent;
    }

    private static PrSnapshot With(
        PrComment[]? comments = null, PrVote[]? votes = null, PrCheck[]? checks = null, PrState state = PrState.Open) =>
        new(state, comments ?? [], votes ?? [], checks ?? []);

    private static PrCheck Failed(string run) => new("build", run, PrCheckStatus.Failed);

    [Fact]
    public async Task Existing_comments_and_votes_are_the_baseline_and_not_reported()
    {
        var tracker = new FakeTracker { Snapshot = With([new("1", "ann", "old")], [new("bob", 10)]) };
        var watcher = new PrWatcher(tracker, tracker, new PrWatchLimits(), TestClock.At(Start));

        await watcher.PollOnceAsync(Pr, default);
        await watcher.PollOnceAsync(Pr, default);

        Assert.Empty(tracker.Notices);
    }

    [Fact]
    public async Task A_new_comment_is_reported_once_and_asks_a_person()
    {
        var tracker = new FakeTracker();
        var watcher = new PrWatcher(tracker, tracker, new PrWatchLimits(), TestClock.At(Start));
        await watcher.PollOnceAsync(Pr, default);

        tracker.Snapshot = With([new("1", "ann", "please rename")]);
        await watcher.PollOnceAsync(Pr, default);
        await watcher.PollOnceAsync(Pr, default);

        var notice = Assert.Single(tracker.Notices);
        Assert.Equal(PrNoticeKind.NewComment, notice.Kind);
        Assert.True(notice.AsksPerson);
        Assert.Contains("please rename", notice.Message);
    }

    [Fact]
    public async Task A_changed_vote_is_reported_and_only_a_blocking_vote_asks_a_person()
    {
        var tracker = new FakeTracker { Snapshot = With(votes: [new("bob", 0)]) };
        var watcher = new PrWatcher(tracker, tracker, new PrWatchLimits(), TestClock.At(Start));
        await watcher.PollOnceAsync(Pr, default);

        tracker.Snapshot = With(votes: [new("bob", 10)]);
        await watcher.PollOnceAsync(Pr, default);
        tracker.Snapshot = With(votes: [new("bob", -5)]);
        await watcher.PollOnceAsync(Pr, default);

        Assert.Collection(
            tracker.Notices,
            n => { Assert.Equal(PrNoticeKind.VoteChanged, n.Kind); Assert.False(n.AsksPerson); },
            n => { Assert.Equal(PrNoticeKind.VoteChanged, n.Kind); Assert.True(n.AsksPerson); });
    }

    [Fact]
    public async Task A_failed_check_is_reported_even_at_the_first_read_and_once_per_run()
    {
        var tracker = new FakeTracker { Snapshot = With(checks: [Failed("1")]) };
        var watcher = new PrWatcher(tracker, tracker, new PrWatchLimits { MaxFailedCheckRuns = 3 }, TestClock.At(Start));

        await watcher.PollOnceAsync(Pr, default);
        await watcher.PollOnceAsync(Pr, default);

        var notice = Assert.Single(tracker.Notices);
        Assert.Equal(PrNoticeKind.CheckFailed, notice.Kind);
    }

    [Fact]
    public async Task Stop_rule_failed_check_runs_stops_and_asks_when_the_limit_is_passed()
    {
        var tracker = new FakeTracker();
        var watcher = new PrWatcher(tracker, tracker, new PrWatchLimits { MaxFailedCheckRuns = 2 }, TestClock.At(Start));

        tracker.Snapshot = With(checks: [Failed("1")]);
        await watcher.PollOnceAsync(Pr, default);
        tracker.Snapshot = With(checks: [Failed("2")]);
        var second = await watcher.PollOnceAsync(Pr, default);
        tracker.Snapshot = With(checks: [Failed("3")]);
        var third = await watcher.PollOnceAsync(Pr, default);

        Assert.Equal(PrWatchOutcome.Watching, second.Outcome);
        Assert.Equal(PrWatchOutcome.Stopped, third.Outcome);
        var last = tracker.Notices[^1];
        Assert.Equal(PrNoticeKind.LimitReached, last.Kind);
        Assert.True(last.AsksPerson);
    }

    [Fact]
    public async Task Stop_rule_polls_stops_before_the_next_read()
    {
        var tracker = new FakeTracker();
        var watcher = new PrWatcher(tracker, tracker, new PrWatchLimits { MaxPolls = 2 }, TestClock.At(Start));

        await watcher.PollOnceAsync(Pr, default);
        await watcher.PollOnceAsync(Pr, default);
        var result = await watcher.PollOnceAsync(Pr, default);

        Assert.Equal(PrWatchOutcome.Stopped, result.Outcome);
        Assert.Equal(2, tracker.Reads);
        Assert.Equal(PrNoticeKind.LimitReached, Assert.Single(tracker.Notices).Kind);
    }

    [Fact]
    public async Task Stop_rule_time_stops_when_the_minutes_are_used()
    {
        var clock = TestClock.At(Start);
        var tracker = new FakeTracker();
        var watcher = new PrWatcher(tracker, tracker, new PrWatchLimits { MaxMinutes = 30 }, clock);

        await watcher.PollOnceAsync(Pr, default);
        clock.Advance(TimeSpan.FromMinutes(29));
        var before = await watcher.PollOnceAsync(Pr, default);
        clock.Advance(TimeSpan.FromMinutes(1));
        var after = await watcher.PollOnceAsync(Pr, default);

        Assert.Equal(PrWatchOutcome.Watching, before.Outcome);
        Assert.Equal(PrWatchOutcome.Stopped, after.Outcome);
        Assert.Contains("30 minutes", after.StopReason);
        Assert.True(tracker.Notices[^1].AsksPerson);
    }

    [Fact]
    public async Task Stop_rule_cost_stops_when_the_spend_reaches_the_cap()
    {
        var tracker = new FakeTracker { Spent = 4.99m };
        var watcher = new PrWatcher(tracker, tracker, new PrWatchLimits { MaxCostUsd = 5m }, TestClock.At(Start));

        var before = await watcher.PollOnceAsync(Pr, default);
        tracker.Spent = 5m;
        var after = await watcher.PollOnceAsync(Pr, default);

        Assert.Equal(PrWatchOutcome.Watching, before.Outcome);
        Assert.Equal(PrWatchOutcome.Stopped, after.Outcome);
        Assert.Equal(1, tracker.Reads);
        Assert.True(tracker.Notices[^1].AsksPerson);
    }

    [Fact]
    public async Task A_stopped_watch_asks_once_and_reads_no_more()
    {
        var tracker = new FakeTracker();
        var watcher = new PrWatcher(tracker, tracker, new PrWatchLimits { MaxPolls = 1 }, TestClock.At(Start));

        await watcher.PollOnceAsync(Pr, default);
        await watcher.PollOnceAsync(Pr, default);
        await watcher.PollOnceAsync(Pr, default);

        Assert.Equal(1, tracker.Reads);
        Assert.Single(tracker.Notices);
    }

    [Theory]
    [InlineData(PrState.Merged)]
    [InlineData(PrState.Abandoned)]
    public async Task A_pull_request_that_is_not_open_ends_the_watch(PrState state)
    {
        var tracker = new FakeTracker { Snapshot = With(state: state) };
        var watcher = new PrWatcher(tracker, tracker, new PrWatchLimits(), TestClock.At(Start));

        var result = await watcher.PollOnceAsync(Pr, default);

        Assert.Equal(PrWatchOutcome.Ended, result.Outcome);
        Assert.False(Assert.Single(tracker.Notices).AsksPerson);
    }

    [Fact]
    public async Task Run_polls_on_the_clock_until_a_limit_stops_it()
    {
        var clock = TestClock.At(Start);
        var tracker = new FakeTracker();
        var watcher = new PrWatcher(tracker, tracker, new PrWatchLimits { MaxPolls = 3, PollSeconds = 60 }, clock);

        var run = watcher.RunAsync(Pr, default);
        await Wait.UntilAsync(() => run.IsCompleted, "the watch to stop", clock, TimeSpan.FromSeconds(60));

        Assert.Equal(PrWatchOutcome.Stopped, (await run).Outcome);
        Assert.Equal(3, tracker.Reads);
    }

    [Fact]
    public void The_tracker_interface_can_only_read_and_notify()
    {
        var methods = typeof(IPrTracker).GetMethods().Select(m => m.Name).OrderBy(n => n).ToArray();

        Assert.Equal(["GetSnapshotAsync", "NotifyAsync"], methods);
    }

    [Fact]
    public void Failed_check_runs_come_from_the_retry_table_and_every_cap_has_a_ceiling()
    {
        var table = new PoolFailureConfig
        {
            Steps = new Dictionary<string, StepRetryPolicy> { ["testFailure"] = new() { Retries = 3 } },
        };

        Assert.Equal(4, PrWatchLimits.From(table).MaxFailedCheckRuns);
        Assert.Equal(2, PrWatchLimits.From(new PoolFailureConfig()).MaxFailedCheckRuns);

        var clamped = new PrWatchLimits { MaxPolls = 99999, MaxMinutes = 99999, MaxCostUsd = 999m, MaxFailedCheckRuns = 99, PollSeconds = 1 }.Clamp();
        Assert.Equal(PrWatchLimits.CeilingMaxPolls, clamped.MaxPolls);
        Assert.Equal(PrWatchLimits.CeilingMaxMinutes, clamped.MaxMinutes);
        Assert.Equal(PrWatchLimits.CeilingMaxCostUsd, clamped.MaxCostUsd);
        Assert.Equal(PoolFailureConfig.MaxRetries + 1, clamped.MaxFailedCheckRuns);
        Assert.Equal(PrWatchLimits.MinPollSeconds, clamped.PollSeconds);
    }
}
