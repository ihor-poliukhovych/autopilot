using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Pool;

/// <summary>
/// The lease rules shared by <see cref="TaskRunLock"/> and <see cref="ProjectRunLock"/> (ADR 0193). A lock row has a
/// random token and an expiry. The holder renews the expiry, release checks the token, and a lease that ran out is
/// dead even when a new process got the same process id. A row from before migration 038 has neither value and
/// keeps the process-id rule.
/// </summary>
internal static class LockLease
{
    public static string NewToken() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// True when the holder of a lock row still counts: its process is alive, its pool has not gone silent, and
    /// (for a leased row) its lease has not run out. The heartbeat or the holder's own timer renews the lease.
    /// </summary>
    public static bool IsLive(SqliteConnection connection, string projectKey, int pid, string? expiresAt, DateTimeOffset now, Func<int, bool> isAlive, TimeSpan staleAfter)
    {
        if (!isAlive(pid))
        {
            return false;
        }

        if (!Expired(expiresAt, now))
        {
            return !PoolStateStore.IsSilent(connection, projectKey, pid, now, staleAfter);
        }

        // Task 1206 (ADR 0260): an expired lease with an old beat of a live process that started before that beat is a hung run, not a dead one.
        var beats = Db.Query(connection, r => r.GetString(0), "SELECT beat_at FROM pool_heartbeats WHERE project_key = $k AND pid = $p", ("$k", projectKey), ("$p", pid));
        return beats.Count > 0 && PoolStateStore.StartedBefore(pid, Db.ParseStamp(beats[0]));
    }

    /// <summary>True when the lease of a row ran out. An old row without a lease never expires by time.</summary>
    public static bool Expired(string? expiresAt, DateTimeOffset now) => expiresAt is not null && Db.ParseStamp(expiresAt) <= now;

    /// <summary>Holds one lease: renews it on a timer until disposed, and releases the row by its token.</summary>
    public sealed class Handle : IDisposable
    {
        private readonly Workspace.Workspace _workspace;
        private readonly TimeProvider _clock;
        private readonly TimeSpan _lease;
        private readonly string _renewSql;
        private readonly string _releaseSql;
        private readonly (string Name, object? Value)[] _keys;
        private readonly string _token;
        private readonly ITimer _timer;
        private int _released;

        /// <param name="renewSql">Sets <c>expires_at = $e</c> of the row named by the keys and <c>$t</c>.</param>
        /// <param name="releaseSql">Deletes the row named by the keys and <c>$t</c>.</param>
        public Handle(Workspace.Workspace workspace, TimeProvider clock, TimeSpan lease, string renewSql, string releaseSql, (string Name, object? Value)[] keys, string token)
        {
            _workspace = workspace;
            _clock = clock;
            _lease = lease;
            _renewSql = renewSql;
            _releaseSql = releaseSql;
            _keys = keys;
            _token = token;
            var every = lease / 3;
            _timer = clock.CreateTimer(_ => TryRenew(), null, every, every);
        }

        /// <summary>Extends the lease from now. Returns false when the row is gone or has another token.</summary>
        public bool Renew()
        {
            using var connection = _workspace.Open();
            return Db.Execute(connection, _renewSql, [.. _keys, ("$t", _token), ("$e", Db.Stamp(_clock.GetUtcNow() + _lease))]) > 0;
        }

        private void TryRenew()
        {
            if (Volatile.Read(ref _released) != 0)
            {
                return;
            }

            try
            {
                Renew();
            }
            catch (SqliteException)
            {
                // The database was busy: the next tick renews, and the lease is a third longer than the tick several times over.
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _timer.Dispose();
                try
                {
                    using var connection = _workspace.Open();
                    Db.Execute(connection, _releaseSql, [.. _keys, ("$t", _token)]);
                }
                catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6)
                {
                    // The database stayed busy past the wait: the run has already reported it. The row expires on its own
                    // and is taken over by the next run, so a throwing Dispose must not hide the result.
                }
            }
        }
    }
}
