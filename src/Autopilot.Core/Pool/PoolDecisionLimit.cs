using Autopilot.Core.Config;

namespace Autopilot.Core.Pool;

/// <summary>
/// The pool master's decision limit: at most <see cref="PoolMasterConfig.DecisionLimit"/> real decisions in
/// any <see cref="PoolMasterConfig.DecisionWindow"/>, a sliding window over the decisions stored in the workspace, so
/// it holds across runs. At the limit a task is not parked: it stays queued and waits until the oldest decision leaves
/// the window. Only a decision the master really made counts: a refused ask, a master that could not run or gave no
/// answer, and a put-back by code count nothing.
/// <para>
/// A caller asks with <see cref="TryReserve"/> before it runs the master, then says <see cref="Made"/> when the master
/// decided, or <see cref="Unused"/> when it did not. A reservation holds a place, so tasks that ask at the same time
/// never go past the limit together.
/// </para>
/// </summary>
public sealed class PoolDecisionLimit
{
    /// <summary>How the text of a task waiting for the window starts (slot detail and wait reason).</summary>
    public const string WaitPrefix = "waits for the pool master's decision window";

    private readonly Func<PoolMasterConfig> _config;
    private readonly PoolStateStore? _state;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();

    // Without a store the decisions of this instance are all there is.
    private readonly List<DateTimeOffset> _made = [];
    private int _reserved;

    public PoolDecisionLimit(Func<PoolMasterConfig> config, PoolStateStore? state, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(clock);
        _config = config;
        _state = state;
        _clock = clock;
    }

    /// <summary>Holds a place for one decision. False at the limit: the caller does not ask the master.</summary>
    public bool TryReserve()
    {
        var config = _config();
        lock (_gate)
        {
            if (InWindow(config).Count + _reserved >= config.DecisionLimit)
            {
                return false;
            }

            _reserved++;
            return true;
        }
    }

    /// <summary>True when a place is free now (nothing is reserved by this call).</summary>
    public bool HasRoom()
    {
        var config = _config();
        lock (_gate)
        {
            return InWindow(config).Count + _reserved < config.DecisionLimit;
        }
    }

    /// <summary>The master decided: the reserved place becomes a decision in the window.</summary>
    public void Made(string workItemId)
    {
        var config = _config();
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            _reserved = Math.Max(0, _reserved - 1);
            if (_state is null)
            {
                _made.Add(now);
            }
            else
            {
                _state.CountMasterDecision(workItemId, now, now - config.DecisionWindow);
            }
        }
    }

    /// <summary>The master did not decide (refused, could not run, no answer): the place is free again.</summary>
    public void Unused()
    {
        lock (_gate)
        {
            _reserved = Math.Max(0, _reserved - 1);
        }
    }

    /// <summary>
    /// True when a place is free now or the window frees one before <paramref name="deadline"/> (any time without one):
    /// a run with nothing else to do may wait for it. One look at the clock answers both, so a decision that leaves the
    /// window between two looks can never make both answers "no".
    /// </summary>
    public bool HasRoomBy(DateTimeOffset? deadline)
    {
        var config = _config();
        lock (_gate)
        {
            var inWindow = InWindow(config);
            if (inWindow.Count + _reserved < config.DecisionLimit)
            {
                return true;
            }

            return FreeAt(inWindow, _reserved, config) is { } opens && (deadline is null || opens < deadline);
        }
    }

    /// <summary>
    /// When the window frees a place, or null when no time is known: a place is free now, only reservations hold the
    /// places (they free themselves), or the limit is 0.
    /// </summary>
    public DateTimeOffset? FreeAt()
    {
        var config = _config();
        lock (_gate)
        {
            return FreeAt(InWindow(config), _reserved, config);
        }
    }

    /// <summary>The wait text of a task held by the limit: names the limit and when it answers again.</summary>
    public string WaitText(TimeZoneInfo? zone = null) => Text(_config(), FreeAt(), zone ?? _clock.LocalTimeZone);

    /// <summary>
    /// For readers outside a run (the Pool page): when the stored window frees a place, or null when it is not full.
    /// </summary>
    public static DateTimeOffset? FreeAt(PoolStateStore state, PoolMasterConfig config, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(config);
        return FreeAt(state.MasterDecisionsSince(now - config.DecisionWindow), 0, config);
    }

    /// <summary>For readers outside a run (the Pool page): whether the stored window has a free place now.</summary>
    public static bool HasRoom(PoolStateStore state, PoolMasterConfig config, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(config);
        return state.MasterDecisionsSince(now - config.DecisionWindow).Count < config.DecisionLimit;
    }

    /// <summary>"waits for the pool master's decision window: its limit of 100 decisions in 6 h is reached; it answers again after 14:05".</summary>
    public static string Text(PoolMasterConfig config, DateTimeOffset? freeAt, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(config);
        var when = freeAt is { } at
            ? $"it answers again after {TimeZoneInfo.ConvertTime(at, zone):HH:mm}"
            : "it answers again when a place is free";
        return $"{WaitPrefix}: its limit of {config.DecisionLimit} decisions in {config.DecisionWindowHours} h is reached; {when}";
    }

    /// <summary>
    /// Puts the tasks an older build parked at its per-run decision limit back into the pool, with the dependents parked
    /// behind them (the dependent and root park codes). Such a park was never the task's fault, so its failures and reviews stay as they
    /// were. Returns the ids put back, in the order of the parks.
    /// </summary>
    public static IReadOnlyList<string> ReturnParked(PoolStateStore state, PoolService pool)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(pool);
        var parks = state.Parked();
        var back = new HashSet<string>(parks.Where(p => ParkCodes.CodeOf(p) == ParkCode.DecisionLimit).Select(p => p.WorkItemId), StringComparer.Ordinal);
        for (var grew = back.Count > 0; grew;)
        {
            grew = false;
            foreach (var p in parks)
            {
                if (!back.Contains(p.WorkItemId) && ParkCodes.CodeOf(p) == ParkCode.DependencyParked && ParkCodes.DependencyOf(p.Reason) is { } root && back.Contains(root))
                {
                    grew = back.Add(p.WorkItemId) || grew;
                }
            }
        }

        var queued = pool.List().Select(e => e.WorkItemId).ToHashSet(StringComparer.Ordinal);
        var returned = new List<string>();
        foreach (var p in parks.Where(p => back.Contains(p.WorkItemId)))
        {
            state.RemoveParked(p.WorkItemId);
            if (!queued.Contains(p.WorkItemId))
            {
                pool.Add(p.WorkItemId);
            }

            returned.Add(p.WorkItemId);
        }

        return returned;
    }

    private IReadOnlyList<DateTimeOffset> InWindow(PoolMasterConfig config)
    {
        var since = _clock.GetUtcNow() - config.DecisionWindow;
        if (_state is not null)
        {
            return _state.MasterDecisionsSince(since);
        }

        _made.RemoveAll(t => t <= since);
        return [.. _made];
    }

    private static DateTimeOffset? FreeAt(IReadOnlyList<DateTimeOffset> inWindow, int reserved, PoolMasterConfig config)
    {
        var over = inWindow.Count + reserved - config.DecisionLimit;
        if (over < 0)
        {
            return null;
        }

        // The (over + 1)th oldest decision leaving the window frees one place. Reserved places free themselves.
        return over < inWindow.Count ? inWindow[over] + config.DecisionWindow : null;
    }
}
