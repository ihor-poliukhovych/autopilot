using System.Globalization;

namespace Autopilot.Core.Pool;

/// <summary>
/// Task 1199. Starts the pool again when its heartbeat is older than <see cref="Limit"/> and the machine did not restart (a restart
/// is the scheduled start's job). A fresh heartbeat, a person's pause, an empty pool or a live run: nothing happens. One line in
/// <c>pool.log</c> says <c>restarted by watchdog</c>. The start is made once per limit, so a run that has not beaten yet is not doubled.
/// </summary>
public sealed class PoolWatchdog(PoolStateStore state, PoolService pool, Func<int, bool> isProcessAlive, Func<int?> start, TimeSpan limit)
{
    /// <summary>How old the last heartbeat may be before the pool is started again.</summary>
    public static readonly TimeSpan DefaultLimit = TimeSpan.FromMinutes(5);

    private DateTimeOffset? _lastStart;

    public TimeSpan Limit => limit;

    /// <summary>Looks once. Returns true when it started the pool.</summary>
    public bool Check(DateTimeOffset now, DateTimeOffset? hostBooted = null)
    {
        // A run that ended on its own removed its heartbeat row; only a run that was cut off leaves one behind.
        if (state.LastHeartbeat() is not { } last || now - last.At <= limit || state.Beats().Count == 0)
        {
            return false;
        }

        var booted = hostBooted ?? DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        if (booted > last.At && booted <= now)
        {
            return false; // the host restarted: the scheduled start handles that
        }

        if (_lastStart is { } before && now - before <= limit)
        {
            return false;
        }

        if (pool.List().Count == 0 || state.CurrentPause() is not null)
        {
            return false;
        }

        if (state.IsRunAlive(now, PoolStateStore.DefaultStaleAfter, isProcessAlive, Environment.ProcessId))
        {
            return false;
        }

        _lastStart = now;
        var pid = start();
        var inv = CultureInfo.InvariantCulture;
        state.AppendPoolLog(now.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", inv) + " restarted by watchdog: last heartbeat "
            + last.At.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", inv) + " is older than " + limit.TotalMinutes.ToString("0.#", inv)
            + " min, no host restart" + (pid is { } p ? "; started pid " + p.ToString(inv) : string.Empty));
        return true;
    }
}
