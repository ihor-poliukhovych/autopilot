namespace Autopilot.ClaudeCode.TestSlots;

/// <summary>The time limit of one agent run. It stands still while the agent waits for a test slot (ADR 0343).</summary>
public sealed class AgentRunDeadline : IDisposable
{
    private readonly Lock _lock = new();
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _source;
    private TimeSpan _left;
    private long _runningSince;
    private int _pauses;
    private bool _disposed;

    public AgentRunDeadline(TimeSpan limit, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _left = limit;
        _runningSince = _clock.GetTimestamp();
        _source = new CancellationTokenSource(limit, _clock);
    }

    /// <summary>Cancelled when the time is over.</summary>
    public CancellationToken Token => _source.Token;

    /// <summary>Stops the time until the result is disposed. Pauses that overlap count once.</summary>
    public IDisposable Pause()
    {
        lock (_lock)
        {
            if (_pauses++ == 0 && !_disposed)
            {
                _left -= _clock.GetElapsedTime(_runningSince);
                _source.CancelAfter(Timeout.InfiniteTimeSpan);
            }
        }

        return new Paused(this);
    }

    private void Resume()
    {
        lock (_lock)
        {
            if (--_pauses == 0 && !_disposed)
            {
                _runningSince = _clock.GetTimestamp();
                _source.CancelAfter(_left > TimeSpan.Zero ? _left : TimeSpan.Zero);
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _source.Dispose();
        }
    }

    private sealed class Paused(AgentRunDeadline owner) : IDisposable
    {
        private int _ended;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0)
            {
                owner.Resume();
            }
        }
    }
}
