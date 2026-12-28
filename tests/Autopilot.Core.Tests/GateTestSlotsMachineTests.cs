using Autopilot.Core.Facts;
using Autopilot.Core.Pool;
using Autopilot.TestSupport;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0262: the limit between processes. Two instances that share only the folder stand for two pool processes.</summary>
public sealed class GateTestSlotsMachineTests : IDisposable
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private GateTestSlots Pool(TimeSpan? poll = null) => new(Path.Combine(_temp, GateTestSlots.FolderName), poll ?? Poll);

    // onWait runs when the first look found nothing, before AcquireAsync returns: no pause is needed to see that a gate waits.
    private static Task<IDisposable> Take(GateTestSlots pool, int limit = 1, Action? onWait = null) =>
        pool.AcquireAsync(limit, onWait, CancellationToken.None);

    private static Task<IDisposable> Granted(Task<IDisposable> request) => Wait.ForAsync(request, "a test slot");

    private bool TurnIsHeld()
    {
        try
        {
            using var turn = new FileStream(Path.Combine(_temp, GateTestSlots.FolderName, "turn.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    [Fact]
    public async Task A_slot_held_by_one_pool_is_not_given_to_another_until_it_is_released()
    {
        var waited = 0;
        var first = await Granted(Take(Pool()));

        var second = Take(Pool(), onWait: () => waited++);
        Assert.False(second.IsCompleted);
        Assert.Equal(1, waited);

        first.Dispose();
        using var lease = await Granted(second);
    }

    [Fact]
    public async Task A_pool_that_waits_is_served_before_the_next_gate_of_the_pool_that_released()
    {
        var a = Pool();
        var b = Pool();
        var first = await Granted(Take(a));
        var other = Take(b);
        var again = Take(a);

        first.Dispose();
        var lease = await Granted(other);
        Assert.False(again.IsCompleted);

        lease.Dispose();
        using var last = await Granted(again);
    }

    [Fact]
    public async Task A_pool_that_waited_lets_another_pool_look_before_its_next_gate_does()
    {
        var a = Pool(TimeSpan.FromMilliseconds(500));
        var b = Pool(TimeSpan.FromSeconds(3));
        var first = await Granted(Take(a, limit: 2));
        var second = await Granted(Take(a, limit: 2));
        var fromB = Take(b, limit: 2);
        var nextFromB = Take(b, limit: 2);
        var fromA = Take(a, limit: 2);

        first.Dispose();
        using var held = await Granted(fromB);
        await Wait.UntilAsync(TurnIsHeld, "a waiting gate that holds the turn");
        second.Dispose();

        using var lease = await Granted(fromA);
        Assert.False(nextFromB.IsCompleted);
        lease.Dispose();
        using var last = await Granted(nextFromB);
    }

    [Fact]
    public async Task With_different_limits_the_higher_one_takes_the_high_slots_and_leaves_slot_1_to_the_lower_one()
    {
        using var two = await Granted(Take(Pool(), limit: 2));
        var waited = false;

        using var one = await Granted(Take(Pool(), onWait: () => waited = true));
        Assert.False(waited);

        var third = Take(Pool(), limit: 2);
        Assert.False(third.IsCompleted);
        one.Dispose();
        using var lease = await Granted(third);
    }

    [Fact]
    public async Task A_folder_that_cannot_be_used_is_reported_once_and_leaves_the_limit_of_the_process()
    {
        Directory.CreateDirectory(_temp);
        var file = Path.Combine(_temp, "in-the-way");
        await File.WriteAllTextAsync(file, "a file, not a folder");
        var pool = new GateTestSlots(file, Poll);
        var reasons = new List<string>();

        var first = await Granted(pool.AcquireAsync(1, null, CancellationToken.None, reasons.Add));
        var second = pool.AcquireAsync(1, null, CancellationToken.None, reasons.Add);
        Assert.False(second.IsCompleted);
        first.Dispose();
        using var lease = await Granted(second);

        Assert.Single(reasons);
    }

    [Fact]
    public async Task A_small_run_takes_the_extra_slot_at_once_while_the_normal_slot_is_held_and_two_small_runs_do_not_overlap()
    {
        using var full = await Granted(Take(Pool()));
        var waitedLarge = false;
        var large = Take(Pool(), onWait: () => waitedLarge = true);
        Assert.True(waitedLarge);

        var waitedSmall = false;
        var small = await Granted(Pool().Extra.AcquireAsync(1, () => waitedSmall = true, CancellationToken.None));
        Assert.False(waitedSmall);

        var second = Pool().Extra.AcquireAsync(1, null, CancellationToken.None);
        Assert.False(second.IsCompleted);
        Assert.False(large.IsCompleted);
        small.Dispose();
        using var next = await Granted(second);
        Assert.False(large.IsCompleted);
        full.Dispose();
        using var last = await Granted(large);
    }

    [Fact]
    public async Task A_small_run_that_says_nothing_in_the_extra_slot_is_repeated_in_the_normal_queue_and_only_the_second_result_counts()
    {
        var pool = Pool();
        var ran = new List<string>();
        var notes = new List<string>();

        var result = await GateTestSlots.RunSmallAsync(
            slot =>
            {
                ran.Add(slot);
                return Task.FromResult((Value: slot == GateTestSlots.ExtraSlotName ? "timed out" : "passed", Untrusted: slot == GateTestSlots.ExtraSlotName));
            },
            slot => slot == GateTestSlots.ExtraSlotName ? pool.Extra.AcquireAsync(1, null, CancellationToken.None) : pool.AcquireAsync(1, null, CancellationToken.None),
            notes.Add);

        Assert.Equal("passed", result);
        Assert.Equal([GateTestSlots.ExtraSlotName, GateTestSlots.NormalSlotName], ran);
        Assert.Single(notes);
        using var free = await Granted(Take(pool));
    }

    [Fact]
    public void A_wait_for_a_slot_shows_on_the_pool_slot_and_is_reported_with_its_minutes()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero));
        var lines = new List<string>();
        var steps = new List<GateStepNote?>();
        var waits = new List<(DateTimeOffset Since, TimeSpan Waited)>();
        var progress = new GateProgress(lines.Add, steps.Add, clock, reportWait: (since, waited) => waits.Add((since, waited)));

        var since = clock.GetUtcNow();
        var wait = progress.SlotWait("gate-head");
        clock.Advance(TimeSpan.FromMinutes(12));
        var slot = new PoolSlot("001", "running", null, since, "approve", Step: steps[^1]);

        Assert.Equal("approve: waits for a test slot, 12 min", PoolSlotText.Describe(slot, clock.GetUtcNow()));
        wait.Dispose();
        Assert.Null(steps[^1]);
        Assert.Equal((since, TimeSpan.FromMinutes(12)), Assert.Single(waits));
        Assert.Contains("gate-head waited 12 min for a test slot", Assert.Single(lines), StringComparison.Ordinal);
    }
}
