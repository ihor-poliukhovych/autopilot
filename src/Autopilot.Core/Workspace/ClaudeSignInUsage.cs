using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Workspace;

/// <summary>The usage of one sign-in as Claude Code reported it (ADR 0331). Percents and reset times may be empty.</summary>
public sealed record ClaudeUsageReading(double? SessionPercent, DateTimeOffset? SessionResetsAt, double? WeekPercent, DateTimeOffset? WeekResetsAt);

/// <summary>One row of <c>claude_sign_in_usage</c>: the last good reading, when it was taken, when it was last asked for, and why the last ask failed.</summary>
public sealed record ClaudeSignInUsageRow(
    string Name, ClaudeUsageReading Reading, DateTimeOffset? ReadAt, DateTimeOffset CheckedAt, string? Error)
{
    /// <summary>True when the reading was taken at most <paramref name="maxAge"/> before <paramref name="now"/>. An old reading is never shown or used as a current one.</summary>
    public bool IsCurrent(DateTimeOffset now, TimeSpan maxAge) => ReadAt is { } at && now - at <= maxAge && now >= at - TimeSpan.FromMinutes(5);
}

/// <summary>The text of <c>claude -p "/usage"</c> and the time of the reading from <c>.claude.json</c>. Never throws: what cannot be read is null.</summary>
public static partial class ClaudeUsageParser
{
    /// <summary>Reads the 5-hour and weekly lines. Null when neither percent is found. <paramref name="reference"/> picks the year of a reset time that names none.</summary>
    public static ClaudeUsageReading? Parse(string? text, DateTimeOffset reference)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var session = Line(text, SessionLine(), reference);
        var week = Line(text, WeekLine(), reference);
        return session.Percent is null && week.Percent is null
            ? null
            : new ClaudeUsageReading(session.Percent, session.Reset, week.Percent, week.Reset);
    }

    /// <summary>
    /// When Claude Code took the reading: <c>cachedUsageUtilization.fetchedAtMs</c> of the <c>.claude.json</c> in the config folder
    /// (the home folder for the default sign-in). Null when the file or the field is missing.
    /// </summary>
    public static DateTimeOffset? FetchedAt(string? json)
    {
        try
        {
            using var document = JsonDocument.Parse(json ?? string.Empty);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("cachedUsageUtilization", out var cache)
                && cache.ValueKind == JsonValueKind.Object
                && cache.TryGetProperty("fetchedAtMs", out var ms)
                && ms.ValueKind == JsonValueKind.Number
                && ms.TryGetInt64(out var value) && value > 0)
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(value);
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentOutOfRangeException)
        {
            // Not a reading we can date.
        }

        return null;
    }

    /// <summary>The file read for <see cref="FetchedAt(string?)"/>: <c>.claude.json</c> in the sign-in's folder, or in the home folder for the default one.</summary>
    public static DateTimeOffset? FetchedAt(ClaudeSignIn signIn)
    {
        try
        {
            var folder = signIn.ConfigFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var path = Path.Combine(folder, ".claude.json");
            return File.Exists(path) ? FetchedAt(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static (double? Percent, DateTimeOffset? Reset) Line(string text, Regex pattern, DateTimeOffset reference)
    {
        var match = pattern.Match(text);
        if (!match.Success || !double.TryParse(match.Groups["p"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent) || percent is < 0 or > 1000)
        {
            return (null, null);
        }

        var reset = match.Groups["reset"].Success ? ParseReset(match.Groups["reset"].Value.Trim(), match.Groups["zone"].Value.Trim(), reference) : null;
        return (percent, reset);
    }

    private static DateTimeOffset? ParseReset(string text, string zone, DateTimeOffset reference)
    {
        var m = ResetTime().Match(text);
        if (!m.Success)
        {
            return null;
        }

        try
        {
            var tz = zone.Length == 0 ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(zone);
            var month = DateTime.ParseExact(m.Groups["mon"].Value, "MMM", CultureInfo.InvariantCulture).Month;
            var day = int.Parse(m.Groups["day"].Value, CultureInfo.InvariantCulture);
            var hour = int.Parse(m.Groups["h"].Value, CultureInfo.InvariantCulture) % 12;
            var minute = m.Groups["min"].Success ? int.Parse(m.Groups["min"].Value, CultureInfo.InvariantCulture) : 0;
            if (m.Groups["ap"].Value.Equals("pm", StringComparison.OrdinalIgnoreCase))
            {
                hour += 12;
            }

            DateTimeOffset At(int year) => new(TimeZoneInfo.ConvertTimeToUtc(new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified), tz), TimeSpan.Zero);

            if (m.Groups["year"].Success)
            {
                return At(int.Parse(m.Groups["year"].Value, CultureInfo.InvariantCulture));
            }

            var year = TimeZoneInfo.ConvertTime(reference, tz).Year;
            var guess = At(year);
            return guess < reference - TimeSpan.FromDays(2) ? At(year + 1) : guess;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"Current session:\s*(?<p>\d+(?:\.\d+)?)\s*%\s*used(?:[^\r\n]*?resets\s+(?<reset>[^\r\n(]+?)\s*(?:\((?<zone>[^)\r\n]*)\))?\s*$)?", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex SessionLine();

    [GeneratedRegex(@"Current week \(all models\):\s*(?<p>\d+(?:\.\d+)?)\s*%\s*used(?:[^\r\n]*?resets\s+(?<reset>[^\r\n(]+?)\s*(?:\((?<zone>[^)\r\n]*)\))?\s*$)?", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex WeekLine();

    [GeneratedRegex(@"^(?<mon>[A-Za-z]{3})[a-z]*\.?\s+(?<day>\d{1,2}),\s*(?:(?<year>\d{4}),\s*)?(?<h>\d{1,2})(?::(?<min>\d{2}))?\s*(?<ap>[ap]m)$", RegexOptions.IgnoreCase)]
    private static partial Regex ResetTime();
}

/// <summary>What one run of <c>claude -p "/usage"</c> gave.</summary>
public sealed record ClaudeUsageAnswer(string Text, bool TimedOut, int ExitCode);

/// <summary>Runs <c>claude -p "/usage"</c> in one sign-in's config folder. Supplied by the host, so Core starts no Claude Code itself.</summary>
public delegate Task<ClaudeUsageAnswer> ClaudeUsageProbe(ClaudeSignIn signIn, CancellationToken ct);

/// <summary>
/// Keeps the usage of each sign-in in <c>claude_sign_in_usage</c> (ADR 0331). One check per sign-in per <see cref="Interval"/> for
/// the whole workspace: a check is claimed by writing <c>checked_at</c> under <c>BEGIN IMMEDIATE</c>, so pools in other processes
/// skip it. It is called from the pool loop, never from a run's path. A failure is stored in <c>error</c>, warned once and never stops anything.
/// </summary>
public sealed class ClaudeSignInUsageReader(
    Workspace workspace, ClaudeUsageProbe probe, TimeProvider? clock = null, Func<ClaudeSignIn, DateTimeOffset?>? fetchedAt = null, Action<string>? warn = null)
{
    /// <summary>How often the usage of the workspace is asked for.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    /// <summary>A reading taken longer ago than this is not shown or used as a current one.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(15);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Func<ClaudeSignIn, DateTimeOffset?> _fetchedAt = fetchedAt ?? ClaudeUsageParser.FetchedAt;

    /// <summary>Asks the sign-ins that are due. With fewer than two sign-ins nothing is asked. Returns how many were asked.</summary>
    public async Task<int> RefreshAsync(CancellationToken ct, Action<string>? warnHere = null)
    {
        var list = new ClaudeSignIns(new WorkspaceSettings(workspace)).List();
        if (list.Count < 2)
        {
            return 0;
        }

        var asked = 0;
        foreach (var signIn in list)
        {
            if (Claim(signIn.Name) is not { } previous)
            {
                continue;
            }

            asked++;
            var (reading, readAt, error) = await AskAsync(signIn, ct).ConfigureAwait(false);
            Store(signIn.Name, reading, readAt, error);
            if (error is not null && error != previous.Error)
            {
                var line = $"The usage of the Claude sign-in \"{signIn.Name}\" could not be used: {error} The pool takes turns between the sign-ins.";
                warn?.Invoke(line);
                warnHere?.Invoke(line);
            }
        }

        return asked;
    }

    /// <summary>The stored rows of the sign-ins in the list, by name.</summary>
    public static IReadOnlyDictionary<string, ClaudeSignInUsageRow> Rows(Workspace workspace, IEnumerable<string> names)
    {
        var wanted = names.ToHashSet(StringComparer.Ordinal);
        using var connection = workspace.Open();
        return Db.Query(connection,
                r => new ClaudeSignInUsageRow(
                    r.GetString(0),
                    new ClaudeUsageReading(r.IsDBNull(1) ? null : r.GetDouble(1), Db.ParseStampOrNull(r, 2), r.IsDBNull(3) ? null : r.GetDouble(3), Db.ParseStampOrNull(r, 4)),
                    Db.ParseStampOrNull(r, 5), Db.ParseStamp(r.GetString(6)), r.IsDBNull(7) ? null : r.GetString(7)),
                "SELECT name, session_percent, session_resets_at, week_percent, week_resets_at, read_at, checked_at, error FROM claude_sign_in_usage")
            .Where(row => wanted.Contains(row.Name))
            .ToDictionary(row => row.Name, StringComparer.Ordinal);
    }

    /// <summary>Forgets the reading of a sign-in, so a name that is used again never shows the reading of another account.</summary>
    public static void Forget(Workspace workspace, string name)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "DELETE FROM claude_sign_in_usage WHERE name = $n", ("$n", name));
    }

    private ClaimedCheck? Claim(string name)
    {
        var now = _clock.GetUtcNow();
        using var connection = workspace.Open();
        Db.Execute(connection, "BEGIN IMMEDIATE");
        try
        {
            var rows = Db.Query(connection, r => new ClaimedCheck(Db.ParseStamp(r.GetString(0)), r.IsDBNull(1) ? null : r.GetString(1)),
                "SELECT checked_at, error FROM claude_sign_in_usage WHERE name = $n", ("$n", name));
            if (rows.Count > 0 && now - rows[0].At < Interval && now >= rows[0].At)
            {
                Db.Execute(connection, "COMMIT");
                return null;
            }

            Db.Execute(connection,
                "INSERT INTO claude_sign_in_usage (name, checked_at) VALUES ($n, $t) ON CONFLICT(name) DO UPDATE SET checked_at = $t",
                ("$n", name), ("$t", Db.Stamp(now.ToUniversalTime())));
            Db.Execute(connection, "COMMIT");
            return new ClaimedCheck(now, rows.Count > 0 ? rows[0].Error : null);
        }
        catch
        {
            Db.Execute(connection, "ROLLBACK");
            throw;
        }
    }

    private async Task<(ClaudeUsageReading? Reading, DateTimeOffset? ReadAt, string? Error)> AskAsync(ClaudeSignIn signIn, CancellationToken ct)
    {
        ClaudeUsageAnswer answer;
        try
        {
            answer = await probe(signIn, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, null, $"Claude Code could not be started ({ex.Message}).");
        }

        if (answer.TimedOut)
        {
            return (null, null, "\"claude -p /usage\" did not answer in time.");
        }

        var now = _clock.GetUtcNow();
        if (ClaudeUsageParser.Parse(answer.Text, now) is not { } reading)
        {
            return (null, null, "The answer of \"claude -p /usage\" could not be read.");
        }

        if (_fetchedAt(signIn) is not { } at)
        {
            return (null, null, "The time of the reading is not known (no cachedUsageUtilization.fetchedAtMs in .claude.json), so it may be old.");
        }

        if (now - at > MaxAge)
        {
            return (null, null, $"The reading is older than {(int)MaxAge.TotalMinutes} minutes (Claude Code answered from its cache).");
        }

        return (reading, at, null);
    }

    private void Store(string name, ClaudeUsageReading? reading, DateTimeOffset? readAt, string? error)
    {
        using var connection = workspace.Open();
        if (reading is null)
        {
            Db.Execute(connection, "UPDATE claude_sign_in_usage SET error = $e WHERE name = $n", ("$e", error), ("$n", name));
            return;
        }

        Db.Execute(connection,
            "UPDATE claude_sign_in_usage SET session_percent = $sp, session_resets_at = $sr, week_percent = $wp, week_resets_at = $wr, read_at = $ra, error = NULL WHERE name = $n",
            ("$sp", reading.SessionPercent), ("$sr", reading.SessionResetsAt is { } s ? Db.Stamp(s.ToUniversalTime()) : null),
            ("$wp", reading.WeekPercent), ("$wr", reading.WeekResetsAt is { } w ? Db.Stamp(w.ToUniversalTime()) : null),
            ("$ra", readAt is { } r ? Db.Stamp(r.ToUniversalTime()) : null), ("$n", name));
    }

    private sealed record ClaimedCheck(DateTimeOffset At, string? Error);
}
