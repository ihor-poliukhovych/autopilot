using System.Globalization;
using System.Text;
using AnswerVerdict = Autopilot.Core.Pool.MasterAnswering.AnswerVerdict;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using Autopilot.Core.Triage;

namespace Autopilot.Core.Pool;

public sealed partial class PoolRunner
{
    /// <summary>
    /// Beats while the run lives and removes its beat when it ends, so only a run that died leaves a stale one. It beats on
    /// a timer of its own (task 1001), not only when the run's loop turns: a long silent step, such as a test run that
    /// prints nothing, never makes a live pool look dead. The timer beats only while there is evidence of life: the loop
    /// beat within <c>staleAfter</c>, or a child process the run started is still alive. A loop that hangs with no child
    /// left stops the beats, so its heartbeat gets old; while its process lives the run is reported, not recovered
    /// (ADR 0263). A failed write writes a line to the pool log, at most one per tick, and the next tick tries again.
    /// </summary>
    private sealed class Heartbeat : IDisposable
    {
        private readonly PoolStateStore? _state;
        private readonly int _pid;
        private readonly TimeProvider _clock;
        private readonly ITimer? _timer;
        private readonly object _gate = new();
        private readonly TimeSpan _staleAfter;
        private readonly Func<bool> _childAlive;
        private DateTimeOffset _loopAt;
        private bool _failureLogged;
        private bool _ended;

        public Heartbeat(PoolStateStore? state, int pid, TimeProvider clock, TimeSpan interval, TimeSpan staleAfter, Func<bool> childAlive)
        {
            _state = state;
            _pid = pid;
            _clock = clock;
            _staleAfter = staleAfter;
            _childAlive = childAlive;
            Touch();
            if (state is not null && interval > TimeSpan.Zero)
            {
                // Not faster than every 5 seconds: a short interval only paces the run's loop, it is no reason for a write every few milliseconds.
                var every = interval < TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : interval;
                _timer = clock.CreateTimer(_ => TouchQuietly(), null, every, every);
            }
        }

        /// <summary>The run's loop is alive: it beats and says so. A failed write is logged and the loop goes on.</summary>
        public void Touch()
        {
            lock (_gate)
            {
                var now = _clock.GetUtcNow();
                _loopAt = now;
                Write(now);
            }
        }

        // A busy database or a full disk skips this beat; the next one comes with the next tick.
        private void TouchQuietly()
        {
            try
            {
                lock (_gate)
                {
                    _failureLogged = false;
                    var now = _clock.GetUtcNow();
                    if (!_ended && (now - _loopAt <= _staleAfter || _childAlive()))
                    {
                        Write(now);
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                // The store went away with the run.
            }
        }

        // Called under _gate.
        private void Write(DateTimeOffset now)
        {
            try
            {
                _state?.Beat(_pid, now);
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
            {
                // The loop turns far more often than the timer ticks: one line per tick is enough.
                if (!_failureLogged)
                {
                    _failureLogged = true;
                    _state!.AppendPoolLog($"{now.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture)} heartbeat write failed (pid {_pid}): {ex.GetType().Name}: {ex.Message.ReplaceLineEndings(" ")}");
                }
            }
        }

        public void Dispose()
        {
            _timer?.Dispose();
            try
            {
                lock (_gate)
                {
                    _ended = true;
                    _state?.EndBeat(_pid);
                }
            }
            catch (Microsoft.Data.Sqlite.SqliteException e) when (e.SqliteErrorCode is 5 or 6)
            {
                // Busy past the wait: the run has already reported it. The beat goes stale and is recovered by the next run.
            }
        }
    }
}
