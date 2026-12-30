using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Scheduling;

/// <summary>
/// A prompt that Autopilot runs by itself as a headless agent in the project's repository folder.
/// Not to be confused with <see cref="SchedulePlan"/>, the night run of the pool.
/// </summary>
public sealed record PromptSchedule(string Id, string Name, string Prompt, string Repeat, string At)
{
    public const int DefaultTimeLimitMinutes = 45;

    /// <summary>The date of a once-only schedule (repeat <c>none</c>), <c>yyyy-MM-dd</c>.</summary>
    public string? Date { get; init; }

    /// <summary>Null means the project's default agent model.</summary>
    public string? Model { get; init; }

    public int TimeLimitMinutes { get; init; } = DefaultTimeLimitMinutes;

    public IReadOnlyList<string> McpServers { get; init; } = [];

    public IReadOnlyList<string> ExtraWriteFolders { get; init; } = [];

    /// <summary>Extra shell commands (the prefix format of <c>roles.*.allowedCommands</c>) that only this schedule's run may use (ADR 0171).</summary>
    public IReadOnlyList<string> AllowedCommands { get; init; } = [];

    /// <summary>
    /// Names of extra environment variables that only this schedule's agent run gets (ADR 0334); never a value. Empty: the same
    /// environment as before. Only a person sets it (CLI or Automations page); the rules of <c>passEnvironment</c> apply.
    /// </summary>
    public IReadOnlyList<string> PassEnvironment { get; init; } = [];

    /// <summary>This schedule's run gets WebFetch, limited to <see cref="WebHosts"/> (ADR 0224).</summary>
    public bool WebFetch { get; init; }

    /// <summary>This schedule's run gets WebSearch (ADR 0224).</summary>
    public bool WebSearch { get; init; }

    /// <summary>The hosts WebFetch may reach, with their subdomains. Required when <see cref="WebFetch"/> is on.</summary>
    public IReadOnlyList<string> WebHosts { get; init; } = [];

    public bool Enabled { get; init; }

    /// <summary>The Claude app task this was copied from once, or null.</summary>
    public string? ImportedFrom { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Once-only: why the automation exists, shown on the row and put at the top of the prompt.</summary>
    public string? Why { get; init; }

    /// <summary>Once-only: what the agent should do, put at the top of the prompt.</summary>
    public string? NextStep { get; init; }

    /// <summary>One of <see cref="ScheduleEventKinds"/> for an automation that fires on an event, else null.</summary>
    public string? EventKind { get; init; }

    /// <summary>The label of a <see cref="ScheduleEventKinds.TaskLabelled"/> trigger; for any other event an optional filter on the task's labels.</summary>
    public string? EventLabel { get; init; }

    /// <summary>Optional filter on the task's source: <c>github</c>, <c>azure-devops</c> or <c>local</c>. Empty matches all.</summary>
    public string? EventSource { get; init; }

    /// <summary>Optional filter on the event's reason (<c>closed</c>, <c>parked</c>, <c>failed</c>, <c>needs-human</c>). Empty matches all.</summary>
    public string? EventReason { get; init; }

    /// <summary>When a once-only automation ran and turned itself off; null until then.</summary>
    public DateTimeOffset? RanAt { get; init; }

    /// <summary>One of <see cref="ScheduleKinds"/> for a built-in automation that runs Autopilot's own code instead of an agent prompt, else null.</summary>
    public string? Kind { get; init; }

    /// <summary>A built-in automation that repeats every this many minutes (5 to 1440) instead of at a time of day; null otherwise.</summary>
    public int? EveryMinutes { get; init; }

    public bool IsBuiltIn => Kind is not null;

    public bool IsEvent => EventKind is not null;

    public bool IsOnce => EventKind is null && Repeat == ScheduleRepeats.None;

    private string FilterText()
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(EventSource))
        {
            parts.Add($"source {EventSource}");
        }

        if (!string.IsNullOrWhiteSpace(EventLabel))
        {
            parts.Add($"label {EventLabel}");
        }

        if (!string.IsNullOrWhiteSpace(EventReason))
        {
            parts.Add($"reason {EventReason}");
        }

        return parts.Count == 0 ? string.Empty : " (" + string.Join(", ", parts) + ")";
    }

    /// <summary>The schedule in words: "every day 03:00", "weekdays 08:30", "Mon 08:00", "on 2026-12-01 09:00", "when a task gets label bug".</summary>
    public string When
    {
        get
        {
            if (EventKind is not null)
            {
                return EventKind switch
                {
                    ScheduleEventKinds.TaskLabelled => $"when a task gets label {EventLabel}",
                    ScheduleEventKinds.PoolRunFinished => "when a pool run finishes",
                    ScheduleEventKinds.TaskRunFailed => "when a task's run fails",
                    _ => $"on event {EventKind}{FilterText()}",
                };
            }

            if (EveryMinutes is { } every)
            {
                return every >= 60 && every % 60 == 0 ? $"every {every / 60} h" : $"every {every} min";
            }

            switch (Repeat)
            {
                case ScheduleRepeats.Daily:
                    return $"every day {At}";
                case ScheduleRepeats.Weekdays:
                    return $"weekdays {At}";
                case ScheduleRepeats.None:
                    return Date is null ? $"once {At}" : $"on {Date} {At}";
            }

            var days = (ScheduleRepeats.DaysOf(Repeat) ?? [])
                .OrderBy(d => d == DayOfWeek.Sunday ? 7 : (int)d)
                .Select(d => d.ToString()[..3]);
            return $"{string.Join(", ", days)} {At}";
        }
    }
}

/// <summary>The built-in automations: they run Autopilot's own code, not an agent prompt (ADR 0101).</summary>
public static class ScheduleKinds
{
    /// <summary>The GitHub issue intake: import, triage, a pool decision and a summary per run.</summary>
    public const string GithubIntake = "github-intake";

    /// <summary>The id of the one schedule of that kind in a project.</summary>
    public const string GithubIntakeId = "github-intake";

    /// <summary>The Azure DevOps intake: import the query, triage, a pool decision and a summary per run (ADR 0175).</summary>
    public const string AdoIntake = "ado-intake";

    /// <summary>The id of the one schedule of that kind in a project.</summary>
    public const string AdoIntakeId = "ado-intake";

    /// <summary>The write-back to the source of a task (ADR 0110): comment and close the GitHub issue, comment and move the Azure DevOps item, from the rules of <c>sync.writeBack</c>.</summary>
    public const string SourceWriteBack = "source-writeback";

    /// <summary>The id of the one schedule of that kind in a project.</summary>
    public const string SourceWriteBackId = "source-writeback";

    /// <summary>The HTTP task source intake: claim, import and queue the ready tasks while no pool run does it (ADR 0261).</summary>
    public const string HttpIntake = "task-source-intake";

    /// <summary>The id of the one schedule of that kind in a project.</summary>
    public const string HttpIntakeId = "task-source-intake";

    public const int MinEveryMinutes = 5;

    public const int MaxEveryMinutes = 1440;

    public static IReadOnlyList<string> All { get; } = [GithubIntake, SourceWriteBack, AdoIntake, HttpIntake];
}

/// <summary>The states of a run of a prompt schedule.</summary>
public static class PromptRunStates
{
    public const string Running = "running";
    public const string Done = "done";
    public const string Failed = "failed";

    /// <summary>Stopped at the time limit. It counts as failed.</summary>
    public const string Stopped = "stopped";

    /// <summary>A scheduled start of an interval schedule that found the previous run still going; it started nothing and is not a failure.</summary>
    public const string Skipped = "skipped";
}

public sealed record PromptRun(string ScheduleId, long Id, DateTimeOffset StartedAt, string State, bool Scheduled)
{
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>The agent's final text, the first 2000 characters.</summary>
    public string? Summary { get; init; }

    public decimal? CostUsd { get; init; }

    public string? LogPath { get; init; }

    public bool NeedsLook => PromptRunRules.NeedsLook(State, Summary);
}

/// <summary>When a run needs a person to look at it. Ported from the earlier Autopilot.</summary>
public static partial class PromptRunRules
{
    public const int SummaryLength = 2000;

    // Anchored to the start of the line, after optional markdown: a report may mention these words about something else.
    [GeneratedRegex(@"^[\s*_#>`-]*(?:(?:stopped|halted|blocked)(?![\p{L}\p{Nd}])|остановлен|остановил)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StoppedPattern();

    /// <summary>True when the first non-empty line of the final text starts by saying the agent stopped, halted or was blocked.</summary>
    public static bool IsStopped(string? text) => StoppedPattern().IsMatch(FirstLine(text));

    /// <summary>The line that says it stopped, which is the first non-empty line; empty for no text.</summary>
    public static string StoppedSummary(string? text) => FirstLine(text);

    /// <summary>A run needs a look when it failed (or was stopped at the time limit), or its final text starts by saying it stopped.</summary>
    public static bool NeedsLook(string state, string? summary) =>
        state is PromptRunStates.Failed or PromptRunStates.Stopped || (state == PromptRunStates.Done && IsStopped(summary));

    /// <summary>The message a Linux tool prints when it needs the user's session bus and the run has no <c>DBUS_SESSION_BUS_ADDRESS</c>.</summary>
    public const string DbusMessage = "Cannot autolaunch D-Bus without X11 $DISPLAY";

    /// <summary>The first 200,000 characters of a run's log, or null when there is none or it cannot be read.</summary>
    public static string? ReadLogStart(string? path)
    {
        try
        {
            if (path is null || !File.Exists(path))
            {
                return null;
            }

            using var reader = new StreamReader(path);
            var buffer = new char[200_000];
            var read = reader.ReadBlock(buffer, 0, buffer.Length);
            return new string(buffer, 0, read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The two variables a Linux tool needs to reach the user's session bus.</summary>
    public static IReadOnlyList<string> DbusVariables { get; } = ["DBUS_SESSION_BUS_ADDRESS", "XDG_RUNTIME_DIR"];

    /// <summary>
    /// A hint when the output of a run (its summary or its log, text the agent wrote) names the D-Bus failure: the schedule
    /// setting that passes <c>DBUS_SESSION_BUS_ADDRESS</c> and <c>XDG_RUNTIME_DIR</c> to this schedule's agent (ADR 0334), and
    /// what it gives the agent. Null when no text has the message, when the schedule already names both variables, and for an
    /// event trigger (it may not have the setting). The message is the run's own text, not a check of the cause.
    /// </summary>
    public static string? EnvironmentHint(PromptSchedule schedule, params string?[] texts)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        if (schedule.EventKind is not null || !texts.Any(t => t is not null && t.Contains(DbusMessage, StringComparison.Ordinal)))
        {
            return null;
        }

        var missing = DbusVariables.Where(v => !schedule.PassEnvironment.Contains(v, StringComparer.OrdinalIgnoreCase)).ToList();
        if (missing.Count == 0)
        {
            return null;
        }

        var all = string.Join(" ", [.. schedule.PassEnvironment, .. missing]);
        return $"The output of the last run contains \"{DbusMessage}\", so the run may not have reached the user's session bus. If the schedule needs the login keyring or 'systemctl --user', pass {string.Join(" and ", missing)} to this schedule's agent only: 'autopilot schedule pass-env {schedule.Id} {all}', or the environment field of the schedule on the Automations page. That gives the agent, everything it starts and the repository code it builds or runs access to the keyring and its secrets. A run started by cron gets a variable only when the crontab sets it.";
    }

    public static string FirstLine(string? text) =>
        (text ?? string.Empty).ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? string.Empty;
}

/// <summary>
/// Stores prompt schedules and their runs (tables <c>prompt_schedules</c> and <c>prompt_runs</c>, per project). The store
/// creates its tables itself, like <c>AgentRunStore</c>, so the schema version does not change (D-030).
/// </summary>
public sealed partial class PromptScheduleStore(Workspace.Workspace workspace, string projectKey, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private static readonly string[] EventSources = [Sync.TaskEventNames.Sources.GitHub, Sync.TaskEventNames.Sources.AzureDevOps, Sync.TaskEventNames.Sources.Local];

    private const string ScheduleColumns =
        "id, name, prompt, repeat, at_time, run_date, model, time_limit_minutes, mcp_servers, extra_write_folders, enabled, imported_from, created_at, updated_at, why, next_step, event_kind, event_label, ran_at, kind, every_minutes, event_source, event_reason, allowed_commands, pass_environment";

    private const string RunColumns = "id, schedule_id, started_at, finished_at, state, summary, cost_usd, log_path, scheduled";

    /// <summary>How long a once-only automation that ran stays in the list, greyed.</summary>
    public static readonly TimeSpan OnceExpiry = TimeSpan.FromDays(14);

    /// <summary>True for a slug: lower-case letters, digits and '-', 1 to 64 characters, starting with a letter or digit.</summary>
    public static bool IsValidId(string? id) => id is not null && IdPattern().IsMatch(id);

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,63}$")]
    private static partial Regex IdPattern();

    /// <summary>Checks and normalizes a schedule, as <see cref="Add"/> and <see cref="Update"/> store it.</summary>
    public static PromptSchedule Validate(PromptSchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        if (!IsValidId(schedule.Id))
        {
            throw new WorkspaceException($"\"{schedule.Id}\" is not a schedule id. Use lower-case letters, digits and '-', for example nightly-docs.");
        }

        if (string.IsNullOrWhiteSpace(schedule.Name))
        {
            throw new WorkspaceException("A schedule needs a name.");
        }

        if (schedule.Kind is not null && !ScheduleKinds.All.Contains(schedule.Kind))
        {
            throw new WorkspaceException($"\"{schedule.Kind}\" is not a built-in automation. Use {string.Join(", ", ScheduleKinds.All)}.");
        }

        // A built-in automation runs code, not a prompt: its prompt is only the text the page shows.
        if (schedule.Kind is null && string.IsNullOrWhiteSpace(schedule.Prompt))
        {
            throw new WorkspaceException("A schedule needs a prompt.");
        }

        // A prompt schedule may repeat every N minutes too; the old rule that only a built-in automation could is removed on purpose.
        if (schedule.EveryMinutes is { } every)
        {
            if (every is < ScheduleKinds.MinEveryMinutes or > ScheduleKinds.MaxEveryMinutes)
            {
                throw new WorkspaceException($"Every N minutes: N is {ScheduleKinds.MinEveryMinutes} to {ScheduleKinds.MaxEveryMinutes}, not {every}.");
            }

            if (schedule.EventKind is not null)
            {
                throw new WorkspaceException("An interval (--every) cannot be combined with an event trigger (--on-event).");
            }

            if (schedule.Date is not null || ScheduleRepeats.Normalize(schedule.Repeat) == ScheduleRepeats.None)
            {
                throw new WorkspaceException("An interval (--every) cannot be combined with a date (--date) or a schedule that does not repeat.");
            }
        }

        var isEvent = schedule.EventKind is not null;
        if (isEvent && !ScheduleEventKinds.IsKind(schedule.EventKind))
        {
            throw new WorkspaceException($"\"{schedule.EventKind}\" is not an event. Use one of: {string.Join(", ", ScheduleEventKinds.All)}.");
        }

        if (isEvent && Blank(schedule.EventSource) is { } eventSource && !EventSources.Contains(eventSource, StringComparer.OrdinalIgnoreCase))
        {
            throw new WorkspaceException($"\"{eventSource}\" is not a source. Use {string.Join(", ", EventSources)}.");
        }

        if (schedule.EventKind == ScheduleEventKinds.TaskLabelled && string.IsNullOrWhiteSpace(schedule.EventLabel))
        {
            throw new WorkspaceException("A trigger on a task label needs the label.");
        }

        // An event automation has no time: it keeps the repeat word "event" and 00:00.
        var at = isEvent ? "00:00" : ScheduleService.NormalizeTime(schedule.At) ?? throw new WorkspaceException($"\"{schedule.At}\" is not a time of day. Use HH:mm, for example 08:30.");
        var repeat = isEvent ? ScheduleEventKinds.RepeatWord : ScheduleRepeats.Normalize(schedule.Repeat);
        string? date = null;
        if (repeat == ScheduleRepeats.None)
        {
            if (schedule.Date is null || !DateOnly.TryParseExact(schedule.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                throw new WorkspaceException("A schedule that does not repeat needs a date: --date yyyy-MM-dd.");
            }

            date = parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        if (schedule.TimeLimitMinutes <= 0)
        {
            throw new WorkspaceException("The time limit must be greater than 0 minutes.");
        }

        foreach (var folder in schedule.ExtraWriteFolders)
        {
            if (!Path.IsPathFullyQualified(folder))
            {
                throw new WorkspaceException($"The extra write folder \"{folder}\" must be an absolute path.");
            }
        }

        if (schedule.McpServers.Any(m => m.TrimStart().StartsWith('@')))
        {
            throw new WorkspaceException("An MCP server name must not start with '@': that prefix is reserved.");
        }

        var commands = CleanCommands(schedule.AllowedCommands);
        var passEnvironment = CleanPassEnvironment(schedule.PassEnvironment);
        if (isEvent && passEnvironment.Length > 0)
        {
            throw new WorkspaceException("A schedule with an event trigger cannot pass environment variables: its prompt carries text that others wrote (task titles, issue text), which could steer an agent that holds the keyring. Remove the variables, or use a time trigger.");
        }

        var hosts = CleanHosts(schedule.WebHosts);
        if (schedule.WebFetch && hosts.Length == 0)
        {
            throw new WorkspaceException("WebFetch needs at least one allowed host: add --web-host <host> (for example --web-host www.sec.gov).");
        }

        if (!schedule.WebFetch && hosts.Length > 0)
        {
            throw new WorkspaceException("--web-host only applies with --allow-tool WebFetch.");
        }

        return schedule with
        {
            WebHosts = hosts,
            AllowedCommands = commands,
            PassEnvironment = passEnvironment,
            At = at,
            Repeat = repeat,
            Date = date,
            Name = schedule.Name.Trim(),
            Why = Blank(schedule.Why),
            NextStep = Blank(schedule.NextStep),
            EventLabel = isEvent ? Blank(schedule.EventLabel) : null,
            EventSource = isEvent ? Blank(schedule.EventSource)?.ToLowerInvariant() : null,
            EventReason = isEvent ? Blank(schedule.EventReason) : null,
        };
    }

    /// <summary>
    /// Trims the lines and refuses a line with a shell operator (by the rules of the shell check of a run) or an
    /// <c>autopilot</c> command: the autopilot commands of a scheduled run are fixed (D-073, ADR 0057). The message names the line.
    /// </summary>
    private static string[] CleanCommands(IReadOnlyList<string>? lines)
    {
        var result = new List<string>();
        foreach (var raw in lines ?? [])
        {
            var line = raw?.Trim() ?? string.Empty;
            if (line.Length == 0)
            {
                continue;
            }

            if (line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0].Equals("autopilot", StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceException($"The allowed command \"{line}\" is refused: a scheduled run may call only its fixed autopilot commands, and one that starts a pool, merges, deletes or changes settings never.");
            }

            var decision = Policy.ToolPolicyEvaluator.EvaluateShellCommand(line, [line], []);
            if (!decision.Allowed)
            {
                throw new WorkspaceException($"The allowed command \"{line}\" is refused: {decision.Reason}.");
            }

            if (!result.Contains(line, StringComparer.Ordinal))
            {
                result.Add(line);
            }
        }

        return [.. result];
    }

    /// <summary>
    /// Trims the names and refuses, with a message and no change, a name that is not a variable name or that starts with ANTHROPIC_
    /// or AUTOPILOT_ (never passed to an agent), and the project's <c>apiKeyVariable</c> when given (the key reaches only the claude
    /// process of an api runner). Names only: a value (<c>NAME=value</c>) is not a valid name.
    /// </summary>
    public static string[] CleanPassEnvironment(IReadOnlyList<string>? names, string? apiKeyVariable = null)
    {
        var result = new List<string>();
        foreach (var raw in names ?? [])
        {
            var name = raw?.Trim() ?? string.Empty;
            if (name.Length == 0)
            {
                continue;
            }

            if (!EnvironmentNamePattern().IsMatch(name))
            {
                throw new WorkspaceException($"\"{name}\" is not an environment variable name. Give the name only (letters, digits and '_'), never a value.");
            }

            if (Process.ChildEnvironment.IsNeverPassed(name))
            {
                throw new WorkspaceException($"The variable \"{name}\" is refused: names starting with {string.Join(" or ", Process.ChildEnvironment.NeverPassedPrefixes)} are never passed to an agent.");
            }

            if (apiKeyVariable is not null && string.Equals(name, apiKeyVariable.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceException($"The variable \"{name}\" is refused: it is the project's apiKeyVariable, and the key reaches only the claude process of an api runner.");
            }

            if (!result.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(name);
            }
        }

        return [.. result];
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex EnvironmentNamePattern();

    /// <summary>A host is a bare DNS name (no scheme, path, port or credentials), lower-cased. A local or single-label name is refused: WebFetch never reaches one.</summary>
    private static string[] CleanHosts(IReadOnlyList<string>? hosts)
    {
        var result = new List<string>();
        foreach (var raw in hosts ?? [])
        {
            var host = raw?.Trim().TrimEnd('.').ToLowerInvariant() ?? string.Empty;
            if (host.Length == 0)
            {
                continue;
            }

            if (Uri.CheckHostName(host) != UriHostNameType.Dns || !host.Contains('.', StringComparison.Ordinal)
                || host.EndsWith(".local", StringComparison.Ordinal) || host.EndsWith(".internal", StringComparison.Ordinal)
                || host.EndsWith(".localhost", StringComparison.Ordinal) || host.EndsWith(".lan", StringComparison.Ordinal) || host.EndsWith(".home.arpa", StringComparison.Ordinal))
            {
                throw new WorkspaceException($"The web host \"{raw}\" is refused: give a public host name such as www.sec.gov, without scheme, path or port.");
            }

            if (!result.Contains(host, StringComparer.Ordinal))
            {
                result.Add(host);
            }
        }

        return [.. result];
    }

    // The web settings live in the mcp_servers JSON column as reserved "@web..." entries, so no migration is needed.
    private const string WebFetchEntry = "@web-fetch";
    private const string WebSearchEntry = "@web-search";
    private const string WebHostPrefix = "@web-host:";

    private static string EncodeMcp(PromptSchedule s) => JsonSerializer.Serialize(
        s.McpServers.Concat(s.WebFetch ? [WebFetchEntry] : []).Concat(s.WebSearch ? [WebSearchEntry] : []).Concat(s.WebHosts.Select(h => WebHostPrefix + h)));

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>Stores a new schedule. The id must be free in this project.</summary>
    public PromptSchedule Add(PromptSchedule schedule)
    {
        var valid = Validate(schedule);
        var now = _clock.GetUtcNow();
        valid = valid with { CreatedAt = now, UpdatedAt = now };
        using var connection = Open();
        try
        {
            Db.Execute(connection,
                $"INSERT INTO prompt_schedules (project_key, {ScheduleColumns}) VALUES ($k, $id, $name, $prompt, $repeat, $at, $date, $model, $limit, $mcp, $folders, $on, $from, $created, $updated, $why, $next, $ekind, $elabel, $ran, $kind, $every, $esource, $ereason, $cmds, $penv)",
                Parameters(valid));
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            throw new WorkspaceException($"There is already a schedule with the id \"{valid.Id}\" in project {projectKey}.");
        }

        return valid;
    }

    /// <summary>Replaces everything but the id, the creation time and where it was imported from.</summary>
    public PromptSchedule Update(PromptSchedule schedule)
    {
        var valid = Validate(schedule);
        var current = Get(valid.Id) ?? throw new WorkspaceException($"There is no schedule \"{valid.Id}\" in project {projectKey}.");
        valid = valid with { CreatedAt = current.CreatedAt, ImportedFrom = current.ImportedFrom, RanAt = current.RanAt, UpdatedAt = _clock.GetUtcNow() };
        using var connection = Open();
        Db.Execute(connection,
            "UPDATE prompt_schedules SET name = $name, prompt = $prompt, repeat = $repeat, at_time = $at, run_date = $date, model = $model, time_limit_minutes = $limit, "
            + "mcp_servers = $mcp, extra_write_folders = $folders, enabled = $on, updated_at = $updated, why = $why, next_step = $next, event_kind = $ekind, event_label = $elabel, every_minutes = $every, event_source = $esource, event_reason = $ereason, allowed_commands = $cmds, pass_environment = $penv "
            + "WHERE project_key = $k AND id = $id",
            Parameters(valid));
        return valid;
    }

    /// <summary>The schedules of the project. A once-only automation that ran more than 14 days ago has left the list.</summary>
    public IReadOnlyList<PromptSchedule> List()
    {
        var now = _clock.GetUtcNow();
        return [.. ListAll().Where(s => !IsExpired(s, now))];
    }

    /// <summary>Every stored schedule, expired ones too.</summary>
    public IReadOnlyList<PromptSchedule> ListAll()
    {
        using var connection = Open();
        return Db.Query(connection, ReadSchedule, $"SELECT {ScheduleColumns} FROM prompt_schedules WHERE project_key = $k ORDER BY id", ("$k", projectKey));
    }

    /// <summary>True for a once-only automation that ran and has been off for 14 days.</summary>
    public static bool IsExpired(PromptSchedule schedule, DateTimeOffset now) =>
        schedule.IsOnce && !schedule.Enabled && schedule.RanAt is { } ran && now - ran >= OnceExpiry;

    /// <summary>A once-only automation has run: it turns itself off and stays in the list, greyed, for 14 days.</summary>
    public void MarkOnceDone(string id)
    {
        using var connection = Open();
        Db.Execute(connection, "UPDATE prompt_schedules SET enabled = 0, ran_at = $now, updated_at = $now WHERE project_key = $k AND id = $id",
            ("$now", Db.Stamp(_clock.GetUtcNow())), ("$k", projectKey), ("$id", id));
    }

    /// <summary>True when a run with this once-only key was ever started for the schedule.</summary>
    public bool OnceKeyUsed(string scheduleId, string onceKey)
    {
        using var connection = Open();
        return Db.Query(connection, r => r.GetInt64(0), "SELECT id FROM prompt_runs WHERE project_key = $k AND schedule_id = $s AND once_key = $o LIMIT 1",
            ("$k", projectKey), ("$s", scheduleId), ("$o", onceKey)).Count > 0;
    }

    public PromptSchedule? Get(string id)
    {
        using var connection = Open();
        return Db.Query(connection, ReadSchedule, $"SELECT {ScheduleColumns} FROM prompt_schedules WHERE project_key = $k AND id = $id", ("$k", projectKey), ("$id", id)).FirstOrDefault();
    }

    /// <summary>Removes the schedule and its runs. Returns false when there was none.</summary>
    public bool Remove(string id)
    {
        using var connection = Open();
        var removed = Db.Execute(connection, "DELETE FROM prompt_schedules WHERE project_key = $k AND id = $id", ("$k", projectKey), ("$id", id)) > 0;
        Db.Execute(connection, "DELETE FROM prompt_runs WHERE project_key = $k AND schedule_id = $id", ("$k", projectKey), ("$id", id));
        return removed;
    }

    // ---------- runs ----------

    /// <summary>
    /// Starts a run unless one is running for this schedule, in one statement so two processes cannot both start. A run
    /// that was still "running" long after its time limit (its process died) is closed as failed first. Returns the new
    /// run, or null when a run is already going.
    /// </summary>
    public PromptRun? TryStartRun(string scheduleId, bool scheduled, TimeSpan staleAfter, string? onceKey = null)
    {
        var now = _clock.GetUtcNow();
        using var connection = Open();
        Db.Execute(connection,
            "UPDATE prompt_runs SET state = $failed, finished_at = $now, summary = $why WHERE project_key = $k AND schedule_id = $s AND state = $running AND started_at < $before",
            ("$failed", PromptRunStates.Failed), ("$now", Db.Stamp(now)), ("$why", "The run never finished: its process ended without a result."),
            ("$k", projectKey), ("$s", scheduleId), ("$running", PromptRunStates.Running), ("$before", Db.Stamp(now - staleAfter)));
        // The once-only key is part of the row that starts the run, so it is stored before the agent acts; a second start
        // with the same key inserts nothing (and the unique index stops a race between two processes).
        int started;
        try
        {
            started = Db.Execute(connection,
                "INSERT INTO prompt_runs (project_key, schedule_id, started_at, state, scheduled, once_key) SELECT $k, $s, $now, $running, $sch, $once "
                + "WHERE NOT EXISTS (SELECT 1 FROM prompt_runs WHERE project_key = $k AND schedule_id = $s AND state = $running) "
                + "AND ($once IS NULL OR NOT EXISTS (SELECT 1 FROM prompt_runs WHERE project_key = $k AND schedule_id = $s AND once_key = $once))",
                ("$k", projectKey), ("$s", scheduleId), ("$now", Db.Stamp(now)), ("$running", PromptRunStates.Running), ("$sch", scheduled ? 1 : 0), ("$once", onceKey));
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            started = 0;
        }

        if (started == 0)
        {
            return null;
        }

        using var id = Db.Command(connection, "SELECT last_insert_rowid()");
        return new PromptRun(scheduleId, Convert.ToInt64(id.ExecuteScalar(), CultureInfo.InvariantCulture), now, PromptRunStates.Running, scheduled);
    }

    /// <summary>Records a scheduled start that was skipped because the previous run still runs: a finished run in the state skipped.</summary>
    public PromptRun RecordSkipped(string scheduleId, string reason)
    {
        var now = _clock.GetUtcNow();
        using var connection = Open();
        Db.Execute(connection,
            "INSERT INTO prompt_runs (project_key, schedule_id, started_at, finished_at, state, summary, scheduled) VALUES ($k, $s, $now, $now, $state, $why, 1)",
            ("$k", projectKey), ("$s", scheduleId), ("$now", Db.Stamp(now)), ("$state", PromptRunStates.Skipped), ("$why", reason));
        using var id = Db.Command(connection, "SELECT last_insert_rowid()");
        return new PromptRun(scheduleId, Convert.ToInt64(id.ExecuteScalar(), CultureInfo.InvariantCulture), now, PromptRunStates.Skipped, true) { FinishedAt = now, Summary = reason };
    }

    public void SetLogPath(long runId, string logPath)
    {
        using var connection = Open();
        Db.Execute(connection, "UPDATE prompt_runs SET log_path = $p WHERE id = $id AND project_key = $k", ("$p", logPath), ("$id", runId), ("$k", projectKey));
    }

    /// <summary>Ends a run. The summary is cut to its first 2000 characters.</summary>
    public PromptRun FinishRun(long runId, string state, string? summary, decimal? costUsd)
    {
        var cut = summary is { Length: > PromptRunRules.SummaryLength } ? summary[..PromptRunRules.SummaryLength] : summary;
        using var connection = Open();
        Db.Execute(connection,
            "UPDATE prompt_runs SET state = $state, finished_at = $now, summary = $summary, cost_usd = $cost WHERE id = $id AND project_key = $k",
            ("$state", state), ("$now", Db.Stamp(_clock.GetUtcNow())), ("$summary", cut), ("$cost", costUsd is { } c ? (double)c : null), ("$id", runId), ("$k", projectKey));
        return Db.Query(connection, ReadRun, $"SELECT {RunColumns} FROM prompt_runs WHERE id = $id AND project_key = $k", ("$id", runId), ("$k", projectKey)).First();
    }

    /// <summary>The runs of a schedule, newest first.</summary>
    public IReadOnlyList<PromptRun> Runs(string scheduleId, int limit = 20)
    {
        using var connection = Open();
        return Db.Query(connection, ReadRun,
            $"SELECT {RunColumns} FROM prompt_runs WHERE project_key = $k AND schedule_id = $s ORDER BY started_at DESC, id DESC LIMIT $n",
            ("$k", projectKey), ("$s", scheduleId), ("$n", limit));
    }

    private (string, object?)[] Parameters(PromptSchedule s) =>
    [
        ("$k", projectKey), ("$id", s.Id), ("$name", s.Name), ("$prompt", s.Prompt), ("$repeat", s.Repeat), ("$at", s.At), ("$date", s.Date),
        ("$model", s.Model), ("$limit", s.TimeLimitMinutes), ("$mcp", EncodeMcp(s)),
        ("$folders", JsonSerializer.Serialize(s.ExtraWriteFolders)), ("$on", s.Enabled ? 1 : 0), ("$from", s.ImportedFrom),
        ("$created", Db.Stamp(s.CreatedAt)), ("$updated", Db.Stamp(s.UpdatedAt)),
        ("$why", s.Why), ("$next", s.NextStep), ("$ekind", s.EventKind), ("$elabel", s.EventLabel), ("$ran", s.RanAt is { } ran ? Db.Stamp(ran) : null),
        ("$kind", s.Kind), ("$every", s.EveryMinutes), ("$esource", s.EventSource), ("$ereason", s.EventReason),
        ("$cmds", JsonSerializer.Serialize(s.AllowedCommands)),
        ("$penv", s.PassEnvironment.Count == 0 ? null : JsonSerializer.Serialize(s.PassEnvironment)),
    ];

    private SqliteConnection Open()
    {
        // The tables, the added columns and the indexes come from numbered migrations (ADR 0201).
        return workspace.Open();
    }

    private static PromptSchedule ReadSchedule(SqliteDataReader r)
    {
        var entries = JsonSerializer.Deserialize<string[]>(r.GetString(8)) ?? [];
        return ReadBase(r) with
        {
            McpServers = [.. entries.Where(e => !e.StartsWith('@'))],
            WebFetch = entries.Contains(WebFetchEntry, StringComparer.Ordinal),
            WebSearch = entries.Contains(WebSearchEntry, StringComparer.Ordinal),
            WebHosts = [.. entries.Where(e => e.StartsWith(WebHostPrefix, StringComparison.Ordinal)).Select(e => e[WebHostPrefix.Length..])],
        };
    }

    private static PromptSchedule ReadBase(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4))
    {
        Date = Db.StringOrNull(r, 5),
        Model = Db.StringOrNull(r, 6),
        TimeLimitMinutes = r.GetInt32(7),
        ExtraWriteFolders = JsonSerializer.Deserialize<string[]>(r.GetString(9)) ?? [],
        Enabled = r.GetInt32(10) != 0,
        ImportedFrom = Db.StringOrNull(r, 11),
        CreatedAt = Db.ParseStamp(r.GetString(12)),
        UpdatedAt = Db.ParseStamp(r.GetString(13)),
        Why = Db.StringOrNull(r, 14),
        NextStep = Db.StringOrNull(r, 15),
        EventKind = Db.StringOrNull(r, 16),
        EventLabel = Db.StringOrNull(r, 17),
        RanAt = Db.ParseStampOrNull(r, 18),
        Kind = Db.StringOrNull(r, 19),
        EveryMinutes = r.IsDBNull(20) ? null : r.GetInt32(20),
        EventSource = Db.StringOrNull(r, 21),
        EventReason = Db.StringOrNull(r, 22),
        AllowedCommands = Db.StringOrNull(r, 23) is { } commands ? JsonSerializer.Deserialize<string[]>(commands) ?? [] : [],
        PassEnvironment = Db.StringOrNull(r, 24) is { } names ? JsonSerializer.Deserialize<string[]>(names) ?? [] : [],
    };

    private static PromptRun ReadRun(SqliteDataReader r) => new(r.GetString(1), r.GetInt64(0), Db.ParseStamp(r.GetString(2)), r.GetString(4), r.GetInt32(8) != 0)
    {
        FinishedAt = Db.ParseStampOrNull(r, 3),
        Summary = Db.StringOrNull(r, 5),
        CostUsd = r.IsDBNull(6) ? null : (decimal)r.GetDouble(6),
        LogPath = Db.StringOrNull(r, 7),
    };
}
