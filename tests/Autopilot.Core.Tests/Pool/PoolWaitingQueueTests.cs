using Autopilot.Core.Pool;

namespace Autopilot.Core.Tests;

public sealed class PoolWaitingQueueTests
{
    private static readonly DateTimeOffset T = DateTimeOffset.UnixEpoch;

    private static PoolWaitCounts PerTask(IEnumerable<(string Id, string? Readiness)> queue, IReadOnlyList<ParkedTask> parked, IReadOnlyList<PoolSlot> slots,
        bool masterAnswers, IReadOnlyDictionary<string, string> failures)
    {
        var list = new List<PoolWaitReason>();
        foreach (var q in queue)
        {
            var slot = slots.LastOrDefault(s => s.WorkItemId == q.Id);
            var park = parked.LastOrDefault(p => p.WorkItemId == q.Id);
            if (slot?.State == "running" && park is null) continue;
            list.Add(PoolWaiting.Classify(q.Id, q.Readiness, park, slot, null, masterAnswers, failures.GetValueOrDefault(q.Id)));
        }
        return PoolWaiting.Count(list);
    }

    private static readonly (string, string?)[] Queue =
    [
        ("1", "parked"),
        ("2", "needs an answer"),
        ("3", "not triaged"),
        ("4", "waits for 2"),
        ("5", "ready"),
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Helper_gives_the_same_counts_as_classify_per_task(bool masterAnswers)
    {
        var parked = new[] { new ParkedTask("1", null, "retries used up", T) };
        var failures = new Dictionary<string, string> { ["3"] = "Claude Code is not signed in." };
        var slots = new[] { new PoolSlot("5", "waiting", "all slots are busy", T) };

        var reasons = PoolWaiting.ClassifyQueue(Queue, parked, slots, null, masterAnswers, failures);

        Assert.Equal(5, reasons.Count);
        Assert.Equal(PerTask(Queue, parked, slots, masterAnswers, failures), PoolWaiting.Count(reasons));
    }

    [Fact]
    public void Question_is_for_you_only_when_the_master_does_not_answer()
    {
        var q = new[] { ("2", (string?)"needs an answer") };
        var off = PoolWaiting.Count(PoolWaiting.ClassifyQueue(q, [], [], null, false, new Dictionary<string, string>()));
        Assert.Equal(1, off.You);
        var on = PoolWaiting.Count(PoolWaiting.ClassifyQueue(q, [], [], null, true, new Dictionary<string, string>()));
        Assert.Equal(PoolWaiting.Count([PoolWaiting.Classify("2", "needs an answer", null, null, null, true)]), on);
    }

    [Fact]
    public void Agent_failure_and_dependency_match_classify()
    {
        var q = new[] { ("3", (string?)"not triaged"), ("4", "waits for 2") };
        var failures = new Dictionary<string, string> { ["3"] = "Claude Code is not signed in." };
        var reasons = PoolWaiting.ClassifyQueue(q, [], [], null, false, failures);
        Assert.Equal(PoolWaiting.Classify("3", "not triaged", null, null, null, false, failures["3"]), reasons[0]);
        Assert.Equal(PoolWaiting.Classify("4", "waits for 2", null, null, null, false), reasons[1]);
        Assert.Equal("2", reasons[1].WaitsFor);
    }

    [Fact]
    public void Running_slot_is_left_out_unless_the_task_is_parked()
    {
        var q = new[] { ("1", (string?)"ready"), ("2", "parked") };
        var slots = new[] { new PoolSlot("1", "running", null, T), new PoolSlot("2", "running", null, T) };
        var parked = new[] { new ParkedTask("2", null, "retries used up", T) };

        var reasons = PoolWaiting.ClassifyQueue(q, parked, slots, null, false, new Dictionary<string, string>());

        Assert.Equal(["2"], reasons.Select(r => r.TaskId));
    }

    [Fact]
    public void Last_parked_record_and_last_slot_win()
    {
        var q = new[] { ("1", (string?)"ready") };
        var slots = new[] { new PoolSlot("1", "running", null, T), new PoolSlot("1", "waiting", "all slots are busy", T) };
        var reasons = PoolWaiting.ClassifyQueue(q, [], slots, null, false, new Dictionary<string, string>());
        Assert.Equal(PoolWaiting.Classify("1", "ready", null, slots[1], null, false), Assert.Single(reasons));
    }
}
