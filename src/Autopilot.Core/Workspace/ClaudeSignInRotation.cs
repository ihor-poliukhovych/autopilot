namespace Autopilot.Core.Workspace;

/// <summary>
/// Gives each agent run the next Claude Code sign-in of the workspace in turn (round robin, ADR 0074). The turn is kept in
/// the workspace database, so the processes of the pool share it. With two or more sign-ins that all have a current stored usage
/// reading (ADR 0331) a sign-in with more of its week left gets proportionally more runs, and one at the usage limit gets none while another
/// has room; without readings the turns are as before. With no sign-in added, every run gets <see cref="ClaudeSignIn.Default"/> and nothing is stored.
/// </summary>
public sealed class ClaudeSignInRotation(Workspace workspace, TimeProvider? clock = null, Random? random = null)
{
    private readonly Random? _random = random;

    /// <summary>How long a sign-in stays out after a usage limit whose reset time could not be read.</summary>
    public static readonly TimeSpan UnknownResetWait = TimeSpan.FromMinutes(60);

    private const string LimitKind = "limit";
    private const string LoginKind = "login";
    private const string PlanKind = "plan";

    private readonly ClaudeSignIns _signIns = new(new WorkspaceSettings(workspace));
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The sign-ins in use: the added ones, or the default one when none was added.</summary>
    public IReadOnlyList<ClaudeSignIn> List() => _signIns.List();

    /// <summary>True when sign-ins were added: only then is a sign-in ever taken out of the rotation. With none, the pool behaves as before.</summary>
    public bool HasConfigured => _signIns.Configured().Count > 0;

    /// <summary>
    /// The sign-in the next run takes. Moves the turn on. Sign-ins that are out (limit not yet reset, plan ended, login lost) are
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

        // Only stored readings are looked at here: the reading itself is done by the pool loop, never in the path of a run.
        var usage = UsageStates(usable);
        var withRoom = usable.Where(s => usage[s.Name].Blocked is null).ToList();
        var candidates = withRoom.Count == 0 ? usable : withRoom;
        // When every sign-in is at its limit nothing is weighed: the turns go on as before until Claude Code reports the real limit.
        var weighted = withRoom.Count > 1 && candidates.All(s => usage[s.Name].WeekUsed is not null);

        using var connection = workspace.Open();
        Db.Execute(connection, "BEGIN IMMEDIATE");
        try
        {
            var last = Db.Query(connection, r => r.GetString(0), "SELECT last_name FROM claude_sign_in_turn WHERE id = 1").FirstOrDefault();
            var at = last is null ? -1 : list.ToList().FindIndex(s => s.Name == last);
            var next = weighted
                ? PickByRoom(candidates, usage)
                : Enumerable.Range(1, list.Count).Select(i => list[(at + i) % list.Count]).First(s => candidates.Contains(s));
            Db.Execute(connection,
                "INSERT INTO claude_sign_in_turn (id, last_name, updated_at) VALUES (1, $n, $t) ON CONFLICT(id) DO UPDATE SET last_name = $n, updated_at = $t",
                ("$n", next.Name), ("$t", Db.Stamp(_clock.GetUtcNow())));
            Db.Execute(connection, "COMMIT");
            return next;
        }
        catch
        {
            Db.Execute(connection, "ROLLBACK");
            throw;
        }
    }

    /// <summary>The workspace setting for the usage percent at which a sign-in gets no new run while another has room.</summary>
    public const string UsageLimitSetting = "claude.usageLimitPercent";

    /// <summary>The usage limit when the setting is not set.</summary>
    public const int DefaultUsageLimitPercent = 95;

    /// <summary>The usage limit in percent: the setting (1 to 100), or <see cref="DefaultUsageLimitPercent"/>.</summary>
    public int UsageLimitPercent => new WorkspaceSettings(workspace).GetInt(UsageLimitSetting) is { } v && v is >= 1 and <= 100 ? v : DefaultUsageLimitPercent;

    /// <summary>
    /// What the usage says about one sign-in now. <see cref="Row"/> is the stored row (null before the first check); <see cref="Current"/>
    /// is true only for a reading that is not old. <see cref="Blocked"/> is why it gets no new run ("session" or "week"), null when it has room
    /// or has no current reading. <see cref="WeekUsed"/> is the used part of the week (0 once the week has reset), null without a current reading.
    /// </summary>
    public sealed record UsageState(ClaudeSignInUsageRow? Row, bool Current, string? Blocked, double? WeekUsed);

    /// <summary>The usage state of every sign-in of the list, by name. Reads the database only.</summary>
    public IReadOnlyDictionary<string, UsageState> UsageStates() => UsageStates(_signIns.List());

    private Dictionary<string, UsageState> UsageStates(IEnumerable<ClaudeSignIn> signIns)
    {
        var result = new Dictionary<string, UsageState>(StringComparer.Ordinal);
        var names = signIns.Select(s => s.Name).ToList();
        IReadOnlyDictionary<string, ClaudeSignInUsageRow> rows;
        try
        {
            rows = ClaudeSignInUsageReader.Rows(workspace, names);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            rows = new Dictionary<string, ClaudeSignInUsageRow>();
        }

        var now = _clock.GetUtcNow();
        var limit = UsageLimitPercent;
        foreach (var name in names)
        {
            if (!rows.TryGetValue(name, out var row))
            {
                result[name] = new UsageState(null, false, null, null);
                continue;
            }

            if (!row.IsCurrent(now, ClaudeSignInUsageReader.MaxAge))
            {
                result[name] = new UsageState(row, false, null, null);
                continue;
            }

            var r = row.Reading;
            bool Open(double? percent, DateTimeOffset? resets) => percent is null || percent < limit || (resets is { } at && at <= now);
            var blocked = !Open(r.SessionPercent, r.SessionResetsAt) ? "session" : !Open(r.WeekPercent, r.WeekResetsAt) ? "week" : null;
            double? weekUsed = r.WeekPercent is null ? null : r.WeekResetsAt is { } reset && reset <= now ? 0 : Math.Clamp(r.WeekPercent.Value, 0, 100);
            result[name] = new UsageState(row, true, blocked, weekUsed);
        }

        return result;
    }

    // A sign-in with more of its week left gets proportionally more of the new runs: 7 % used against 90 % used is 93 to 10.
    private ClaudeSignIn PickByRoom(IReadOnlyList<ClaudeSignIn> candidates, IReadOnlyDictionary<string, UsageState> usage)
    {
        var weights = candidates.Select(s => Math.Max(1.0, 100 - usage[s.Name].WeekUsed!.Value)).ToList();
        var point = (_random ?? Random.Shared).NextDouble() * weights.Sum();
        for (var i = 0; i < candidates.Count; i++)
        {
            point -= weights[i];
            if (point < 0)
            {
                return candidates[i];
            }
        }

        return candidates[^1];
    }

    /// <summary>The sign-in of that name: "default" is always the default folder; null when the list has none of that name (it was removed).</summary>
    public ClaudeSignIn? Find(string name) =>
        name == ClaudeSignIn.DefaultName ? ClaudeSignIn.Default : _signIns.Configured().FirstOrDefault(s => s.Name == name);

    /// <summary>One sign-in that is out of the rotation: why, and until when (null: until a person signs in again).</summary>
    public sealed record OutMark(string Name, bool LostLogin, DateTimeOffset? Until, string Reason, DateTimeOffset Since)
    {
        /// <summary>Its plan ended or a payment is due (ADR 0349); a run tries it again after <see cref="Until"/>.</summary>
        public bool PlanEnded { get; init; }
    }

    /// <summary>The sign-ins of the list that are out now, by name. Empty when none was added.</summary>
    public IReadOnlyDictionary<string, OutMark> Out()
    {
        var now = _clock.GetUtcNow();
        return Marks().Where(m => m.LostLogin || m.Until is null || m.Until > now).ToDictionary(m => m.Name, StringComparer.Ordinal);
    }

    /// <summary>
    /// The sign-ins whose plan ended, by name, also while one is due to be tried again: only a run or a check that works ends it,
    /// so what a person has to do does not disappear between two tries.
    /// </summary>
    public IReadOnlyDictionary<string, OutMark> PlansEnded() => Marks().Where(m => m.PlanEnded).ToDictionary(m => m.Name, StringComparer.Ordinal);

    private List<OutMark> Marks()
    {
        if (!HasConfigured)
        {
            return [];
        }

        var names = _signIns.List().Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        using var connection = workspace.Open();
        return [.. Db.Query(connection,
            r => new OutMark(r.GetString(0), r.GetString(1) == LoginKind, Db.ParseStampOrNull(r, 2), r.GetString(3), Db.ParseStamp(r.GetString(4))) { PlanEnded = r.GetString(1) == PlanKind },
            "SELECT name, kind, until_at, reason, since FROM claude_sign_in_out").Where(m => names.Contains(m.Name))];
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
    /// When every sign-in is out, the mark that ends first among those that end by themselves: a usage limit that resets or an
    /// ended plan that is tried again (the pool restarts then). Null when some sign-in is usable or all are signed out.
    /// </summary>
    public OutMark? EarliestBack()
    {
        if (AnyAvailable())
        {
            return null;
        }

        return Out().Values.Where(m => !m.LostLogin && m.Until is not null).MinBy(m => m.Until);
    }

    /// <summary>The time of <see cref="EarliestBack"/>.</summary>
    public DateTimeOffset? EarliestReset() => EarliestBack()?.Until;

    /// <summary>Takes the sign-in out until its usage limit resets (<paramref name="resetAt"/>, or <see cref="UnknownResetWait"/> from now when it is unknown). Does nothing when no sign-in was added.</summary>
    public void MarkLimited(string name, DateTimeOffset? resetAt, string reason)
    {
        if (HasConfigured)
        {
            var now = _clock.GetUtcNow();
            Write(name, LimitKind, resetAt is { } at && at > now ? at : now + UnknownResetWait, reason, now);
        }
    }

    /// <summary>Takes the sign-in out because its plan ended; a run tries it again after <see cref="Evals.PlanEnded.RecheckWait"/>. Does nothing when no sign-in was added.</summary>
    public void MarkPlanEnded(string name)
    {
        if (HasConfigured)
        {
            var now = _clock.GetUtcNow();
            Write(name, PlanKind, now + Evals.PlanEnded.RecheckWait, Evals.PlanEnded.Reason, now);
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

    /// <summary>
    /// The pool is resumed: a person signed in again on every sign-in whose login was lost. A sign-in whose plan ended is tried
    /// again with the next run, and stays named until a run on it works.
    /// </summary>
    public static void ClearLostLogins(Microsoft.Data.Sqlite.SqliteConnection connection) =>
        Db.Execute(connection, "DELETE FROM claude_sign_in_out WHERE kind = 'login'; UPDATE claude_sign_in_out SET until_at = since WHERE kind = 'plan'");

    /// <summary>A real call on this sign-in worked (the doctor or a check): a lost login or an ended plan is over. A usage limit stays.</summary>
    public void ClearLostLogin(string name)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "DELETE FROM claude_sign_in_out WHERE name = $n AND kind IN ('login', 'plan')", ("$n", name));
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
