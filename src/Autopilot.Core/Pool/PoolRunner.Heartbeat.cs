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
    /// a timer of its own (task 1001), not only when the run's loop turns: a long silent step never makes a live pool look
    /// dead. Task 1206 (ADR 0260): the timer beats for the whole run, whether the loop is quiet or not, and a failed write is
    /// logged once and retried at the next tick; it never ends the beating.
    /// </summary>
    private sealed class Heartbeat : IDisposable
    {
        private readonly PoolStateStore? _state;
        private readonly int _pid;
        private readonly TimeProvider _clock;
        private readonly ITimer? _timer;
        private readonly object _gate = new();
        private bool _ended;

        public Heartbeat(PoolStateStore? state, int pid, TimeProvider clock, TimeSpan interval)
        {
            _state = state;
            _pid = pid;
            _clock = clock;
            Touch();
            if (state is not null && interval > TimeSpan.Zero)
            {
                // Not faster than every 5 seconds: a short interval only paces the run's loop, it is no reason for a write every few milliseconds.
                var every = interval < TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : interval;
                _timer = clock.CreateTimer(_ => TouchQuietly(), null, every, every);
            }
        }

        /// <summary>The run's loop is alive: it beats. A failed write is logged and the loop goes on.</summary>
        public void Touch() => BeatLogged();

        // A busy database or a full disk skips this beat; the next one comes with the next tick.
        private void TouchQuietly()
        {
            try
            {
                BeatLogged();
            }
            catch (ObjectDisposedException)
            {
                // The store went away with the run.
            }
        }

        private void BeatLogged()
        {
            lock (_gate)
            {
                if (_ended || _state is null)
                {
                    return;
                }

                var now = _clock.GetUtcNow();
                try
                {
                    _state.Beat(_pid, now);
                }
                catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
                {
                    try
                    {
                        _state.AppendPoolLog($"{now.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture)} heartbeat write failed (pid {_pid}): {ex.GetType().Name}: {ex.Message.ReplaceLineEndings(" ")}; the next beat is tried at the next tick");
                    }
                    catch (Exception log) when (log is IOException or UnauthorizedAccessException)
                    {
                        // The log is a help; a failed log write must not end the beating either.
                    }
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
