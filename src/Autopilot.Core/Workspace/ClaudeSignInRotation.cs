namespace Autopilot.Core.Workspace;

/// <summary>
/// Gives each agent run the next Claude Code sign-in of the workspace in turn (round robin, ADR 0074). The turn is kept in
/// the workspace database, so the processes of the pool share it. No usage percent or token count is looked at. With no
/// sign-in added, every run gets <see cref="ClaudeSignIn.Default"/> and nothing is stored.
/// </summary>
public sealed class ClaudeSignInRotation(Workspace workspace, TimeProvider? clock = null)
{
    /// <summary>How long a sign-in stays out after a usage limit whose reset time could not be read.</summary>
    public static readonly TimeSpan UnknownResetWait = TimeSpan.FromMinutes(60);

    private const string LimitKind = "limit";
    private const string LoginKind = "login";

    private readonly ClaudeSignIns _signIns = new(new WorkspaceSettings(workspace));
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The sign-ins in use: the added ones, or the default one when none was added.</summary>
    public IReadOnlyList<ClaudeSignIn> List() => _signIns.List();

    /// <summary>True when sign-ins were added: only then is a sign-in ever taken out of the rotation. With none, the pool behaves as before.</summary>
    public bool HasConfigured => _signIns.Configured().Count > 0;

    /// <summary>
    /// The sign-in the next run takes. Moves the turn on. Sign-ins that are out (limit not yet reset, login lost) are
    /// skipped; when every one is out, the one that comes back first is given, so the run fails the same way and the pool pauses.
    /// </summary>
    public ClaudeSignIn Next()
    {
        var list = _signIns.List();
        if (list.Count == 1)
        {
            return list[0];
        }

        var outNow = Out();
        var usable = list.Where(s => !outNow.ContainsKey(s.Name)).ToList();
        if (usable.Count == 0)
        {
            return list.OrderBy(s => outNow[s.Name].Until ?? DateTimeOffset.MaxValue).First();
        }

        using var connection = workspace.Open();
        Db.Execute(connection, "BEGIN IMMEDIATE");
        try
        {
            var last = Db.Query(connection, r => r.GetString(0), "SELECT last_name FROM claude_sign_in_turn WHERE id = 1").FirstOrDefault();
            var at = last is null ? -1 : list.ToList().FindIndex(s => s.Name == last);
            var next = Enumerable.Range(1, list.Count).Select(i => list[(at + i) % list.Count]).First(s => usable.Contains(s));
            Db.Execute(connection,
                "INSERT INTO claude_sign_in_turn (id, last_name, updated_at) VALUES (1, $n, $t) ON CONFLICT(id) DO UPDATE SET last_name = $n, updated_at = $t",
                ("$n", next.Name), ("$t", Db.Stamp(DateTimeOffset.UtcNow)));
            Db.Execute(connection, "COMMIT");
            return next;
        }
        catch
        {
            Db.Execute(connection, "ROLLBACK");
            throw;
        }
    }

    /// <summary>The sign-in of that name: "default" is always the default folder; null when the list has none of that name (it was removed).</summary>
    public ClaudeSignIn? Find(string name) =>
        name == ClaudeSignIn.DefaultName ? ClaudeSignIn.Default : _signIns.Configured().FirstOrDefault(s => s.Name == name);

    /// <summary>One sign-in that is out of the rotation: why, and until when (null: until a person signs in again).</summary>
    public sealed record OutMark(string Name, bool LostLogin, DateTimeOffset? Until, string Reason, DateTimeOffset Since);

    /// <summary>The sign-ins of the list that are out now, by name. Empty when none was added.</summary>
    public IReadOnlyDictionary<string, OutMark> Out()
    {
        var result = new Dictionary<string, OutMark>(StringComparer.Ordinal);
        if (!HasConfigured)
        {
            return result;
        }

        var names = _signIns.List().Select(s => s.Name).ToHashSet(StringComparer.Ordinal);

        var now = _clock.GetUtcNow();
        using var connection = workspace.Open();
        foreach (var mark in Db.Query(connection,
            r => new OutMark(r.GetString(0), r.GetString(1) == LoginKind, Db.ParseStampOrNull(r, 2), r.GetString(3), Db.ParseStamp(r.GetString(4))),
            "SELECT name, kind, until_at, reason, since FROM claude_sign_in_out"))
        {
            if (names.Contains(mark.Name) && (mark.LostLogin || mark.Until is null || mark.Until > now))
            {
                result[mark.Name] = mark;
            }
        }

        return result;
    }

    /// <summary>When each sign-in last ran an agent (the start of its latest run), by name. Empty before the first run.</summary>
    public IReadOnlyDictionary<string, DateTimeOffset> LastUse()
    {
        var result = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        try
        {
            using var connection = workspace.Open();
            foreach (var (name, at) in Db.Query(connection, r => (r.GetString(0), r.GetString(1)),
                "SELECT sign_in, MAX(started_at) FROM agent_runs WHERE sign_in IS NOT NULL GROUP BY sign_in"))
            {
                result[name] = Db.ParseStamp(at);
            }
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // No run was recorded yet: the table is created with the first one.
        }

        return result;
    }

    /// <summary>True when a run could start now on a sign-in that is in the rotation. False when every sign-in is out.</summary>
    public bool AnyAvailable()
    {
        var list = _signIns.List();
        var outNow = Out();
        return list.Any(s => !outNow.ContainsKey(s.Name));
    }

    /// <summary>
    /// When every sign-in is out, the earliest reset among those at their usage limit (the pool restarts then); null when
    /// some sign-in is usable or none is at a limit (all are signed out, and a person must sign in).
    /// </summary>
    public DateTimeOffset? EarliestReset()
    {
        if (AnyAvailable())
        {
            return null;
        }

        var resets = Out().Values.Where(m => !m.LostLogin && m.Until is not null).Select(m => m.Until!.Value).ToList();
        return resets.Count == 0 ? null : resets.Min();
    }

    /// <summary>Takes the sign-in out until its usage limit resets (<paramref name="resetAt"/>, or <see cref="UnknownResetWait"/> from now when it is unknown). Does nothing when no sign-in was added.</summary>
    public void MarkLimited(string name, DateTimeOffset? resetAt, string reason)
    {
        if (HasConfigured)
        {
            var now = _clock.GetUtcNow();
            Write(name, LimitKind, resetAt is { } at && at > now ? at : now + UnknownResetWait, reason, now);
        }
    }

    /// <summary>Takes the sign-in out until a person signs in again. Does nothing when no sign-in was added.</summary>
    public void MarkLost(string name, string reason)
    {
        if (HasConfigured)
        {
            Write(name, LoginKind, null, reason, _clock.GetUtcNow());
        }
    }

    /// <summary>A run on this sign-in worked: it is back in the rotation.</summary>
    public void MarkWorking(string name)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "DELETE FROM claude_sign_in_out WHERE name = $n", ("$n", name));
    }

    /// <summary>A person signed in again on every sign-in whose login was lost (the pool is resumed, or the doctor found it signed in).</summary>
    public static void ClearLostLogins(Microsoft.Data.Sqlite.SqliteConnection connection) =>
        Db.Execute(connection, "DELETE FROM claude_sign_in_out WHERE kind = 'login'");

    /// <summary>Same for one sign-in.</summary>
    public void ClearLostLogin(string name)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "DELETE FROM claude_sign_in_out WHERE name = $n AND kind = 'login'", ("$n", name));
    }

    private void Write(string name, string kind, DateTimeOffset? until, string reason, DateTimeOffset now)
    {
        using var connection = workspace.Open();
        Db.Execute(connection,
            "INSERT INTO claude_sign_in_out (name, kind, until_at, reason, since) VALUES ($n, $k, $u, $r, $s) "
            + "ON CONFLICT(name) DO UPDATE SET kind = $k, until_at = $u, reason = $r, since = CASE WHEN claude_sign_in_out.kind = $k THEN claude_sign_in_out.since ELSE $s END",
            ("$n", name), ("$k", kind), ("$u", until is { } u ? Db.Stamp(u) : null), ("$r", reason), ("$s", Db.Stamp(now)));
    }
}
