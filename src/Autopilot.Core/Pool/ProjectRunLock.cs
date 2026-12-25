using Autopilot.Core.Workspace;

namespace Autopilot.Core.Pool;

/// <summary>Another run of the same project holds the lock; the message names the process.</summary>
public sealed class RunLockHeldException(string projectKey, int pid, string owner, DateTimeOffset? oldBeat = null)
    : Exception(oldBeat is { } at
        ? $"Another run is active for project \"{projectKey}\" ({owner}, process {pid}): {PoolStateStore.LiveWithOldBeatText(pid, at)}. It is not started a second time; stop that process if it is hung, or wait for it."
        : $"Another run is active for project \"{projectKey}\" ({owner}, process {pid}). Wait for it to finish, or cancel it.")
{
    public int Pid { get; } = pid;
}

/// <summary>
/// One run per project at a time. The lock is a row in the workspace database with the process id of the
/// holder. A row whose process is gone is stale and is taken over, so a crash never blocks the project.
/// </summary>
public sealed class ProjectRunLock(Workspace.Workspace workspace, Func<int, bool>? isProcessAlive = null, Func<int>? currentPid = null, TimeProvider? clock = null, TimeSpan? staleAfter = null)
{
    private readonly Func<int, bool> _isAlive = isProcessAlive ?? IsAlive;
    private readonly Func<int> _pid = currentPid ?? (() => Environment.ProcessId);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly TimeSpan _staleAfter = staleAfter ?? PoolStateStore.DefaultStaleAfter;

    /// <summary>Takes the lock or throws <see cref="RunLockHeldException"/>. Dispose the result to release it.</summary>
    public IDisposable Acquire(string projectKey, string owner)
    {
        var token = LockLease.NewToken();
        using (var connection = workspace.Open())
        {
            Db.Execute(connection, "BEGIN IMMEDIATE");
            try
            {
                var now = _clock.GetUtcNow();
                var held = Db.Query(connection, r => (Pid: r.GetInt32(0), Owner: r.GetString(1), Expires: Db.StringOrNull(r, 2)),
                    "SELECT pid, owner, expires_at FROM project_locks WHERE project_key = $k", ("$k", projectKey));
                // A lease that ran out is dead even when its process id is alive again; an old row without a lease is dead when its pool stopped beating.
                if (held.Count > 0 && held[0].Pid != _pid()
                    && LockLease.IsLive(connection, projectKey, held[0].Pid, held[0].Expires, now, _isAlive, _staleAfter))
                {
                    var beat = Db.Query(connection, r => Db.ParseStamp(r.GetString(0)), "SELECT beat_at FROM pool_heartbeats WHERE project_key = $k AND pid = $p", ("$k", projectKey), ("$p", held[0].Pid));
                    throw new RunLockHeldException(projectKey, held[0].Pid, held[0].Owner, beat.Count > 0 && now - beat[0] > _staleAfter ? beat[0] : null);
                }

                Db.Execute(connection, "DELETE FROM project_locks WHERE project_key = $k", ("$k", projectKey));
                Db.Execute(connection, "INSERT INTO project_locks (project_key, pid, owner, acquired_at, token, expires_at) VALUES ($k, $p, $o, $t, $tok, $e)",
                    ("$k", projectKey), ("$p", _pid()), ("$o", owner), ("$t", Db.Stamp(now)), ("$tok", token), ("$e", Db.Stamp(now + _staleAfter)));
                Db.Execute(connection, "COMMIT");
            }
            catch
            {
                Db.Execute(connection, "ROLLBACK");
                throw;
            }
        }

        // Jobs and CLI runs never beat; the handle renews the lease on its own timer.
        return new LockLease.Handle(workspace, _clock, _staleAfter,
            "UPDATE project_locks SET expires_at = $e WHERE project_key = $k AND token = $t",
            "DELETE FROM project_locks WHERE project_key = $k AND token = $t",
            [("$k", projectKey)], token);
    }

    /// <summary>The live holder of the project's lock, or null when there is none or it is stale.</summary>
    public (int Pid, string Owner)? Holder(string projectKey)
    {
        using var connection = workspace.Open();
        var held = Db.Query(connection, r => (Pid: r.GetInt32(0), Owner: r.GetString(1), Expires: Db.StringOrNull(r, 2)),
            "SELECT pid, owner, expires_at FROM project_locks WHERE project_key = $k", ("$k", projectKey));
        return held.Count > 0 && LockLease.IsLive(connection, projectKey, held[0].Pid, held[0].Expires, _clock.GetUtcNow(), _isAlive, _staleAfter)
            ? (held[0].Pid, held[0].Owner) : null;
    }

    /// <summary>Removes the project's lock when the given process holds it (used when that process is cancelled).</summary>
    public void ReleaseIfHeldBy(string projectKey, int pid)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "DELETE FROM project_locks WHERE project_key = $k AND pid = $p", ("$k", projectKey), ("$p", pid));
    }

    public static bool IsAlive(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

}
