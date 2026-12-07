using Microsoft.Extensions.Time.Testing;

namespace Autopilot.TestSupport;

/// <summary>A clock a test moves by hand (FakeTimeProvider). Local time is UTC so dates are easy to read.</summary>
public static class TestClock
{
    public static FakeTimeProvider At(DateTimeOffset start)
    {
        var clock = new FakeTimeProvider(start);
        clock.SetLocalTimeZone(TimeZoneInfo.Utc);
        return clock;
    }
}

/// <summary>
/// The one place where tests wait. A test waits for a state or a signal, never for a length of time (docs/TESTING.md).
/// </summary>
public static class Wait
{
    // Only a guard against a hang: the wait ends with a clear message instead of freezing the run. A test never
    // asserts on it, and it is far longer than any wait needs on a machine that runs four agents at once.
    private static readonly TimeSpan HangGuard = TimeSpan.FromMinutes(3);

    // How often a condition is looked at. No result depends on it: it only keeps a waiting test from taking a whole
    // core (and from opening a database in a tight loop) while the code it waits for needs the machine.
    private static readonly TimeSpan BetweenLooks = TimeSpan.FromMilliseconds(50);

    /// <summary>Waits until <paramref name="condition"/> holds. Use it when the code under test has no signal to wait on.</summary>
    public static Task UntilAsync(Func<bool> condition, string what) => UntilAsync(() => Task.FromResult(condition()), what);

    /// <summary>The same for a condition that has to be awaited, such as a request to the web UI.</summary>
    public static async Task UntilAsync(Func<Task<bool>> condition, string what)
    {
        using var guard = new CancellationTokenSource(HangGuard);
        while (!await condition().ConfigureAwait(false))
        {
            if (guard.IsCancellationRequested)
            {
                throw new Xunit.Sdk.XunitException($"Gave up waiting for: {what}.");
            }

            // pause-allowed: polling interval of the Wait helper, no result depends on it
            await Task.Delay(BetweenLooks).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits until <paramref name="condition"/> holds and moves a fake clock by <paramref name="step"/> after every look
    /// that did not, for code that waits on its <see cref="TimeProvider"/> (delays, timeouts, polling).
    /// </summary>
    public static Task UntilAsync(Func<bool> condition, string what, FakeTimeProvider clock, TimeSpan step) =>
        UntilAsync(
            () =>
            {
                if (condition())
                {
                    return true;
                }

                clock.Advance(step);
                return false;
            },
            what);

    /// <summary>Waits for a signal (a task a test or a fake completes) and passes its failure on.</summary>
    public static async Task ForAsync(Task signal, string what)
    {
        try
        {
            await signal.WaitAsync(HangGuard).ConfigureAwait(false);
        }
        catch (TimeoutException) when (!signal.IsCompleted)
        {
            throw new Xunit.Sdk.XunitException($"Gave up waiting for: {what}.");
        }
    }

    /// <summary>The same for a task with a result.</summary>
    public static async Task<T> ForAsync<T>(Task<T> signal, string what)
    {
        await ForAsync((Task)signal, what).ConfigureAwait(false);
        return await signal.ConfigureAwait(false);
    }
}

/// <summary>Lets <c>participants</c> parties meet: every party waits until all have arrived. A test uses it to hold work until a number of things run at once.</summary>
public sealed class Meeting(int participants)
{
    private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _arrived;

    /// <summary>A party arrives and waits for the others.</summary>
    public async Task ArriveAsync()
    {
        if (Interlocked.Increment(ref _arrived) >= participants)
        {
            _all.TrySetResult();
        }

        await _all.Task.ConfigureAwait(false);
    }
}
