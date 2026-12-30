using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>What the Automations page sends to create or change a prompt schedule. Null fields keep what is stored (on a change).</summary>
public sealed record PromptScheduleBody(
    string? Id, string? Name, string? Prompt, string? Repeat, string? At, string? Date, string? Model, int? TimeLimitMinutes,
    string[]? McpServers, string[]? ExtraWriteFolders, bool? Enabled)
{
    /// <summary>Once-only: why it exists and what the agent should do, put at the top of the prompt.</summary>
    public string? Why { get; init; }

    public string? NextStep { get; init; }

    /// <summary>A prompt schedule that repeats every this many minutes (5 to 1440). On a change a missing value keeps it and 0 switches back to a time of day.</summary>
    public int? EveryMinutes { get; init; }

    /// <summary>An event kind makes it an automation on an event; an empty text on a change turns the event trigger off.</summary>
    public string? EventKind { get; init; }

    public string? EventLabel { get; init; }

    public string? EventSource { get; init; }

    public string? EventReason { get; init; }

    /// <summary>Extra shell commands only this schedule's run may use; null keeps the stored list on a change.</summary>
    public string[]? AllowedCommands { get; init; }

    /// <summary>Names of environment variables only this schedule's agent run gets (ADR 0334); null keeps the stored list on a change, an empty list clears it.</summary>
    public string[]? PassEnvironment { get; init; }
}

/// <summary>The Claude app tasks the person ticked in the import checklist.</summary>
public sealed record ScheduleImportBody(string[]? TaskIds);

/// <summary>The prompt schedules of a project for the Automations tab: list, one, create, change, on, off, run now, delete.</summary>
public sealed class ScheduleOperations(WebUiOptions options)
{
    public const int LastRuns = 7;

    public const int DetailRuns = 20;

    private const int LogLimit = 200_000;

    private IScheduler Scheduler => options.Scheduler ?? (OperatingSystem.IsWindows() ? new WindowsTaskScheduler() : new CronScheduler());

    private PromptScheduleStore Store(ProjectScope scope) => new(scope.Workspace, scope.Project.Key);

    private PromptScheduleJobs Jobs(ProjectScope scope) => new(Store(scope), Scheduler, scope.Project.Key, scope.ProgramCommandLine(), JobDefaults.WorkingDirectory(scope.Workspace));

    private ClaudeAppImporter Importer(ProjectScope scope) => new(options.ClaudeTasksFolder ?? ClaudeAppImporter.DefaultTasksFolder(), scope.Project.RepositoryFolder);

    /// <summary>The Claude app tasks that are on, for the checklist: what can be imported (ticked by default), what was imported, what cannot be and why.</summary>
    public object ImportCandidates(ProjectScope scope) => new
    {
        tasks = Importer(scope).Candidates(Store(scope)).Select(c => new
        {
            taskId = c.TaskId,
            name = c.Name,
            when = c.When,
            ticked = c.Ticked,
            imported = c.Imported,
            cannotImport = c.CannotImport,
            extraWriteFolders = c.ExtraWriteFolders,
        }).ToList(),
    };

    /// <summary>Copies the ticked Claude app tasks once. They start off; a task imported before is skipped.</summary>
    public object Import(ProjectScope scope, string[]? taskIds)
    {
        var created = Importer(scope).Import(Store(scope), taskIds ?? [], false);
        return new { created = created.Select(s => s.Id).ToList() };
    }

    private static string RunsFolder(ProjectScope scope) => Path.Combine(scope.Workspace.ProjectFolder(scope.Project.Key), "schedule-runs");

    /// <summary>
    /// Every schedule with its last run and the states of its last 7 runs. A schedule whose last run needs a look comes first,
    /// then by next run (soonest first; none last), then by name.
    /// </summary>
    public async Task<object> ListAsync(ProjectScope scope, CancellationToken ct, DateTimeOffset? now = null)
    {
        // The pool's own night schedule is one more, read-only row, so all timed work of a project is on one page.
        var pool = await new ScheduleService(scope.Workspace, scope.Project.Key, Scheduler, options.Clock).ShowAsync(ct).ConfigureAwait(false);
        var at = now ?? options.Clock.GetUtcNow();
        var store = Store(scope);
        var importer = Importer(scope);
        var rows = store.List().Select(s => Row(store, s, at, options.Clock.LocalTimeZone, importer, scope.Workspace.Root, scope.Project.Key)).ToList();
        // Needing a look first; then rows that are on, by next run (soonest first); then the rest (off, or nothing left to run), by name.
        var ordered = rows
            .OrderByDescending(r => r.NeedsLook)
            .ThenBy(r => r.Next is null ? 1 : 0)
            .ThenBy(r => r.Next ?? DateTimeOffset.MaxValue)
            .ThenBy(r => r.Schedule.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Schedule.Id, StringComparer.Ordinal)
            .ToList();
        return new
        {
            scheduler = Scheduler.Description,
            timeZone = options.Clock.LocalTimeZone.Id,
            on = rows.Count(r => r.Schedule.Enabled),
            off = rows.Count(r => !r.Schedule.Enabled),
            needsLook = rows.Count(r => r.NeedsLook),
            mcpServers = McpServerNames(scope),
            importable = importer.Pending(store).Count,
            claudeApp = ClaudeAppView(importer.Mirror(store, at)),
            pool = pool is null ? null : new
            {
                name = "Pool run",
                when = pool.Plan.When,
                installed = pool.OsError is null ? (bool?)pool.InstalledInOs : null,
                installedState = pool.OsError is null ? (pool.InstalledInOs ? "installed" : "missing") : "unknown",
                installedError = pool.OsError,
                nextRun = pool.Next,
                lastStartedAt = pool.LastStartedAt,
                href = $"#/p/{scope.Project.Key}/pool",
                // ADR 0225: a night-plan job that could not open the workspace left a file; it counts while it is newer than the last recorded start.
                failures = ScheduleFailureMarkers.ReadAll(scope.Workspace.Root, scope.Project.Key)
                    .Where(f => ScheduleFailureMarkers.IsNightJob(f.Key) && (pool.LastStartedAt is not { } last || f.Value.At > last))
                    .OrderByDescending(f => f.Value.At)
                    .Select(f => new { job = ScheduleFailureMarkers.DisplayName(f.Key), at = f.Value.At, version = f.Value.Version, message = f.Value.Message })
                    .ToList(),
            },
            schedules = ordered.Select(r => r.View(false)).ToList(),
        };
    }

    /// <summary>The read-only list of Claude app tasks: no button changes them; a missing field is null and the page says "not in the export".</summary>
    private static object ClaudeAppView(ClaudeAppMirror mirror) => new
    {
        exportedAt = mirror.ExportedAt,
        exportedAtFromFile = mirror.ExportedAtFromFile,
        stale = mirror.Stale,
        tasks = mirror.Tasks.Select(t => new
        {
            taskId = t.TaskId,
            name = t.Name,
            schedule = t.Schedule,
            cron = t.Cron,
            enabled = t.Enabled,
            nextRunAt = t.NextRunAt,
            lastRunAt = t.LastRunAt,
            totalRuns = t.TotalRuns,
            lastSummary = t.LastSummary,
            runs = t.Runs.Select(r => new { status = r.Status, startedAt = r.StartedAt, summary = r.Summary, error = r.Error, needsLook = r.NeedsLook }).ToList(),
        }).ToList(),
    };

    public object Get(ProjectScope scope, string id, DateTimeOffset? now = null)
    {
        var store = Store(scope);
        var schedule = store.Get(id) ?? throw NotFound(scope, id);
        return Row(store, schedule, now ?? options.Clock.GetUtcNow(), options.Clock.LocalTimeZone, Importer(scope), scope.Workspace.Root, scope.Project.Key).View(true);
    }

    public async Task<object> CreateAsync(ProjectScope scope, PromptScheduleBody body, CancellationToken ct)
    {
        var schedule = new PromptSchedule(body.Id?.Trim() ?? string.Empty, body.Name ?? string.Empty, body.Prompt ?? string.Empty, body.Repeat ?? (body.Date is null ? ScheduleRepeats.Daily : ScheduleRepeats.None), body.At ?? string.Empty)
        {
            Date = body.Date,
            EveryMinutes = body.EveryMinutes is > 0 ? body.EveryMinutes : null,
            Model = Blank(body.Model),
            TimeLimitMinutes = body.TimeLimitMinutes ?? PromptSchedule.DefaultTimeLimitMinutes,
            McpServers = body.McpServers ?? [],
            ExtraWriteFolders = Folders(body.ExtraWriteFolders),
            AllowedCommands = body.AllowedCommands ?? [],
            PassEnvironment = body.PassEnvironment ?? [],
            Enabled = body.Enabled ?? false,
            Why = body.Why,
            NextStep = body.NextStep,
            EventKind = Blank(body.EventKind),
            EventLabel = Blank(body.EventLabel),
            EventSource = Blank(body.EventSource),
            EventReason = Blank(body.EventReason),
        };
        var stored = await Jobs(scope).AddAsync(schedule, ct).ConfigureAwait(false);
        return Get(scope, stored.Id);
    }

    /// <summary>Changes a schedule. Its on or off state stays as it is (use on and off); an enabled schedule gets its job installed again.</summary>
    public async Task<object> UpdateAsync(ProjectScope scope, string id, PromptScheduleBody body, CancellationToken ct)
    {
        var current = Store(scope).Get(id) ?? throw NotFound(scope, id);
        var repeat = body.Repeat ?? current.Repeat;
        // An empty event kind turns the event trigger off; a missing one keeps it.
        var eventKind = body.EventKind is null ? current.EventKind : Blank(body.EventKind);
        var changed = current with
        {
            Name = body.Name ?? current.Name,
            Prompt = body.Prompt ?? current.Prompt,
            Repeat = repeat,
            At = body.At ?? current.At,
            Date = repeat == ScheduleRepeats.None ? body.Date ?? current.Date : null,
            EveryMinutes = current.IsBuiltIn ? current.EveryMinutes : body.EveryMinutes is null ? current.EveryMinutes : body.EveryMinutes > 0 ? body.EveryMinutes : null,
            Why = body.Why is null ? current.Why : body.Why,
            NextStep = body.NextStep is null ? current.NextStep : body.NextStep,
            EventKind = eventKind,
            EventLabel = eventKind is null ? null : body.EventLabel is null ? current.EventLabel : Blank(body.EventLabel),
            EventSource = eventKind is null ? null : body.EventSource is null ? current.EventSource : Blank(body.EventSource),
            EventReason = eventKind is null ? null : body.EventReason is null ? current.EventReason : Blank(body.EventReason),
            Model = Blank(body.Model),
            TimeLimitMinutes = body.TimeLimitMinutes ?? current.TimeLimitMinutes,
            McpServers = body.McpServers ?? current.McpServers,
            ExtraWriteFolders = body.ExtraWriteFolders is null ? current.ExtraWriteFolders : Folders(body.ExtraWriteFolders),
            AllowedCommands = body.AllowedCommands ?? current.AllowedCommands,
            PassEnvironment = body.PassEnvironment ?? current.PassEnvironment,
        };
        await Jobs(scope).UpdateAsync(changed, ct).ConfigureAwait(false);
        return Get(scope, id);
    }

    public async Task<object> SetEnabledAsync(ProjectScope scope, string id, bool enabled, CancellationToken ct)
    {
        var schedule = Store(scope).Get(id) ?? throw NotFound(scope, id);
        if (schedule.Kind == ScheduleKinds.GithubIntake)
        {
            // The automation exists while intake.github.enabled is true: its switch and the setting are one.
            scope.Settings.Save(new System.Text.Json.Nodes.JsonObject { ["intake"] = new System.Text.Json.Nodes.JsonObject { ["github"] = new System.Text.Json.Nodes.JsonObject { ["enabled"] = enabled } } });
        }

        if (schedule.Kind == ScheduleKinds.AdoIntake)
        {
            // The automation exists while intake.azureDevOps.enabled is true: its switch and the setting are one.
            scope.Settings.Save(new System.Text.Json.Nodes.JsonObject { ["intake"] = new System.Text.Json.Nodes.JsonObject { ["azureDevOps"] = new System.Text.Json.Nodes.JsonObject { ["enabled"] = enabled } } });
            var saved = scope.Settings.Read().Config.Intake.AzureDevOps;
            await SyncAdoIntakeAsync(scope, saved.Enabled, saved.IntervalMinutes, ct).ConfigureAwait(false);
            return saved.Enabled ? Get(scope, id) : new { id, removed = true };
        }

        if (schedule.Kind == ScheduleKinds.HttpIntake)
        {
            // The automation exists while intake.http.enabled is true: its switch and the setting are one.
            scope.Settings.Save(new System.Text.Json.Nodes.JsonObject { ["intake"] = new System.Text.Json.Nodes.JsonObject { ["http"] = new System.Text.Json.Nodes.JsonObject { ["enabled"] = enabled } } });
            var http = scope.Settings.Read().Config.Intake.Http;
            await SyncHttpIntakeAsync(scope, http.IsComplete, http.IntervalSeconds, ct).ConfigureAwait(false);
            return http.IsComplete ? Get(scope, id) : new { id, removed = true };
        }

        if (schedule.Kind == ScheduleKinds.SourceWriteBack)
        {
            // The automation exists while sync.writeBack is on or in preview: its switch and the setting are one. Off by default;
            // switching it on starts with preview, which stores the exact text and sends nothing (ADR 0110).
            var current = scope.Settings.Read().Config.Sync.WriteBack;
            var mode = !enabled ? WriteBackModes.Off : current.Mode == WriteBackModes.Off ? WriteBackModes.Preview : current.Mode;
            scope.Settings.Save(new System.Text.Json.Nodes.JsonObject { ["sync"] = new System.Text.Json.Nodes.JsonObject { ["writeBack"] = new System.Text.Json.Nodes.JsonObject { ["mode"] = mode } } });
        }

        await Jobs(scope).SetEnabledAsync(id, enabled, ct).ConfigureAwait(false);
        return Get(scope, id);
    }

    /// <summary>The newest run of a schedule, or null when it never ran.</summary>
    public PromptRun? LastRun(ProjectScope scope, string id) => Store(scope).Runs(id, 1).FirstOrDefault();

    /// <summary>
    /// Keeps the built-in write-back automation in step with <c>sync.writeBack</c> and the old <c>intake.github.closeOnMerge</c>
    /// (ADR 0110): with write-back on or in preview it is created and its job installed; with it off its job is removed and the
    /// row stays off in the list.
    /// </summary>
    public async Task SyncSourceWriteBackAsync(ProjectScope scope, bool enabled, CancellationToken ct)
    {
        var current = Store(scope).Get(ScheduleKinds.SourceWriteBackId);
        if (current is not null && current.Kind != ScheduleKinds.SourceWriteBack)
        {
            return; // a schedule of the person's own that uses the id
        }

        if (current is null)
        {
            if (enabled)
            {
                await Jobs(scope).AddAsync(new PromptSchedule(ScheduleKinds.SourceWriteBackId, "Write back to the source", SourceWriteBackText, ScheduleRepeats.Daily, "00:00")
                {
                    Kind = ScheduleKinds.SourceWriteBack,
                    EveryMinutes = SourceWriteBackEveryMinutes,
                    TimeLimitMinutes = 10,
                    Enabled = true,
                }, ct).ConfigureAwait(false);
            }

            return;
        }

        if (enabled && !current.Enabled)
        {
            await Jobs(scope).UpdateAsync(current with { EveryMinutes = SourceWriteBackEveryMinutes, Enabled = true }, ct).ConfigureAwait(false);
        }
        else if (!enabled && current.Enabled)
        {
            await Jobs(scope).SetEnabledAsync(current.Id, false, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Keeps the built-in intake of the HTTP task source in step with <c>intake.http</c> (ADR 0261), as the other intakes are
    /// kept: it takes in the ready tasks while no pool run is alive to do it.
    /// </summary>
    public async Task SyncHttpIntakeAsync(ProjectScope scope, bool enabled, int intervalSeconds, CancellationToken ct)
    {
        var current = Store(scope).Get(ScheduleKinds.HttpIntakeId);
        if (current is not null && current.Kind != ScheduleKinds.HttpIntake)
        {
            return; // a schedule of the person's own that uses the id
        }

        var every = Math.Clamp((int)Math.Ceiling(intervalSeconds / 60d), ScheduleKinds.MinEveryMinutes, ScheduleKinds.MaxEveryMinutes);
        if (current is null)
        {
            if (enabled)
            {
                await Jobs(scope).AddAsync(new PromptSchedule(ScheduleKinds.HttpIntakeId, "Task source intake", HttpIntakeText, ScheduleRepeats.Daily, "00:00")
                {
                    Kind = ScheduleKinds.HttpIntake,
                    EveryMinutes = every,
                    TimeLimitMinutes = 10,
                    Enabled = true,
                }, ct).ConfigureAwait(false);
            }

            return;
        }

        if (enabled)
        {
            await Jobs(scope).UpdateAsync(current with { EveryMinutes = every, Enabled = true }, ct).ConfigureAwait(false);
        }
        else if (current.Enabled)
        {
            await Jobs(scope).SetEnabledAsync(current.Id, false, ct).ConfigureAwait(false);
        }
    }

    private const string HttpIntakeText = "Built-in automation, no agent run. While no pool run is alive, each run claims the ready tasks of the HTTP task source, takes them in and queues them as intake.http.autoQueue says; a running pool does this itself. Settings, section Tasks and tracker, holds the switch and the source.";

    public const int SourceWriteBackEveryMinutes = 15;

    private const string SourceWriteBackText = "Built-in automation, no agent run. Each run reads the task events of the last days (released, closed, parked, ...) and, for each event that a rule of sync.writeBack.events wants, comments on and closes the task's GitHub issue or comments on and moves its Azure DevOps item. In preview mode it stores the exact text and sends nothing. A failed write is tried again on the next run, three times at most. Its rules are set in the project settings; this row only shows them and the last result.";

    /// <summary>
    /// Keeps the built-in GitHub intake automation in step with <c>intake.github</c> (ADR 0101): switched on, it is created (or
    /// updated to the interval) and its job installed; switched off, its job is removed and it stays off in the list.
    /// </summary>
    public async Task SyncGithubIntakeAsync(ProjectScope scope, bool enabled, int intervalMinutes, CancellationToken ct)
    {
        var current = Store(scope).Get(ScheduleKinds.GithubIntakeId);
        if (current is not null && current.Kind != ScheduleKinds.GithubIntake)
        {
            return; // a schedule of the person's own that uses the id
        }

        var every = Math.Clamp(intervalMinutes, ScheduleKinds.MinEveryMinutes, ScheduleKinds.MaxEveryMinutes);
        if (current is null)
        {
            if (enabled)
            {
                await Jobs(scope).AddAsync(new PromptSchedule(ScheduleKinds.GithubIntakeId, "GitHub issue intake", GithubIntakeText, ScheduleRepeats.Daily, "00:00")
                {
                    Kind = ScheduleKinds.GithubIntake,
                    EveryMinutes = every,
                    TimeLimitMinutes = 30,
                    Enabled = true,
                }, ct).ConfigureAwait(false);
            }

            return;
        }

        if (enabled)
        {
            await Jobs(scope).UpdateAsync(current with { EveryMinutes = every, Enabled = true }, ct).ConfigureAwait(false);
        }
        else if (current.Enabled)
        {
            await Jobs(scope).SetEnabledAsync(current.Id, false, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Keeps the built-in Azure DevOps intake automation in step with <c>intake.azureDevOps</c> (ADR 0175): switched on, it is
    /// created (or updated to the interval) and its job installed; switched off, its job is removed and it stays off in the list.
    /// </summary>
    public async Task SyncAdoIntakeAsync(ProjectScope scope, bool enabled, int intervalMinutes, CancellationToken ct)
    {
        var current = Store(scope).Get(ScheduleKinds.AdoIntakeId);
        if (current is not null && current.Kind != ScheduleKinds.AdoIntake)
        {
            return; // a schedule of the person's own that uses the id
        }

        var every = Math.Clamp(intervalMinutes, ScheduleKinds.MinEveryMinutes, ScheduleKinds.MaxEveryMinutes);
        if (current is null)
        {
            if (enabled)
            {
                await Jobs(scope).AddAsync(new PromptSchedule(ScheduleKinds.AdoIntakeId, "Azure DevOps intake", AdoIntakeText, ScheduleRepeats.Daily, "00:00")
                {
                    Kind = ScheduleKinds.AdoIntake,
                    EveryMinutes = every,
                    TimeLimitMinutes = 30,
                    Enabled = true,
                }, ct).ConfigureAwait(false);
            }

            return;
        }

        if (enabled)
        {
            await Jobs(scope).UpdateAsync(current with { EveryMinutes = every, Enabled = true }, ct).ConfigureAwait(false);
        }
        else
        {
            // Off removes the automation with its job (ADR 0175); the setting is the only place that keeps it.
            await Jobs(scope).RemoveScheduleAsync(current.Id, ct).ConfigureAwait(false);
        }
    }

    private const string AdoIntakeText = "Built-in automation. Each run imports the work items of the project's Azure DevOps query as `autopilot ado import` does (read only), triages the new and the not yet triaged or changed ones, and in Autopilot mode lets the pool master decide pool entry (with Undo). Its summary is on this page; only a failed run goes to the Inbox. Settings, section Tasks and tracker, holds the switch and the interval.";

    private const string GithubIntakeText ="Built-in automation. Each run reads the open GitHub issues with the configured labels and creates tasks, triages the new and the still untriaged from-github tasks, and in Autopilot mode lets the pool master decide pool entry (with Undo). Its summary is on this page; only a failed run goes to the Inbox. Settings, section Tasks and tracker, holds the repository, labels and interval.";

    /// <summary>
    /// Starts <c>schedule run &lt;id&gt;</c> in the background, like the Pool page starts <c>pool run</c>. The process creates the
    /// run row, so the page sees it on its next read. Refused (409) while a run of the schedule is going.
    /// </summary>
    public object Run(ProjectScope scope, string id)
    {
        var store = Store(scope);
        var schedule = store.Get(id) ?? throw NotFound(scope, id);
        if (store.Runs(id, 50).FirstOrDefault(r => r.State != PromptRunStates.Skipped) is { State: PromptRunStates.Running })
        {
            throw new ConflictException($"{schedule.Name} is running already.");
        }

        List<string> args = [.. options.Program.Arguments, "schedule", "run", id, "--project", scope.Project.Key, "--workspace", scope.Workspace.Root];
        return new { pid = options.Launcher.Launch(options.Program.File, args, scope.Project.RepositoryFolder) };
    }

    public async Task<object> DeleteAsync(ProjectScope scope, string id, CancellationToken ct)
    {
        var jobs = Jobs(scope);
        var removed = await jobs.RemoveScheduleAsync(id, ct).ConfigureAwait(false);
        return new { removed, note = jobs.RemoveNote };
    }

    /// <summary>The log file of a run, or an empty text when the run wrote none.</summary>
    public object Log(ProjectScope scope, string id, long runId)
    {
        var run = Store(scope).Runs(id, 1000).FirstOrDefault(r => r.Id == runId) ?? throw new NotFoundException($"There is no run {runId} of schedule \"{id}\".");
        var folder = Path.GetFullPath(RunsFolder(scope)) + Path.DirectorySeparatorChar;
        if (run.LogPath is null || !Path.GetFullPath(run.LogPath).StartsWith(folder, StringComparison.OrdinalIgnoreCase) || !File.Exists(run.LogPath))
        {
            return new { text = string.Empty, state = run.State };
        }

        var text = File.ReadAllText(run.LogPath);
        return new { text = text.Length > LogLimit ? text[..LogLimit] + "\n… (cut)" : text, state = run.State };
    }

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string[] Folders(string[]? folders) => [.. (folders ?? []).Select(f => f.Trim()).Where(f => f.Length > 0)];

    private static NotFoundException NotFound(ProjectScope scope, string id) => new($"There is no schedule \"{id}\" in project {scope.Project.Key}.");

    /// <summary>The server names in the project's .mcp.json, which the schedule can switch on.</summary>
    internal static string[] McpServerNames(ProjectScope scope)
    {
        var file = Path.Combine(scope.Project.RepositoryFolder, ".mcp.json");
        try
        {
            if (!File.Exists(file))
            {
                return [];
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            return doc.RootElement.TryGetProperty("mcpServers", out var servers) && servers.ValueKind == JsonValueKind.Object
                ? [.. servers.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)]
                : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static Entry Row(PromptScheduleStore store, PromptSchedule schedule, DateTimeOffset now, TimeZoneInfo zone, ClaudeAppImporter importer, string workspaceRoot, string projectKey)
    {
        var runs = store.Runs(schedule.Id, DetailRuns);

        // A scheduled run that could not open the workspace left a marker file instead of a run. Show it as a failed run
        // (the newest one) until a later run starts, which removes the file.
        if (ScheduleFailureMarkers.Read(workspaceRoot, projectKey, schedule.Id) is { } failure && (runs.Count == 0 || runs[0].StartedAt < failure.At))
        {
            var reason = $"The scheduled run could not start (Autopilot {failure.Version}): {failure.Message}";
            runs = [new PromptRun(schedule.Id, 0, failure.At, PromptRunStates.Failed, true) { FinishedAt = failure.At, Summary = reason }, .. runs];
        }

        // Only an imported schedule that is off can be turned on by mistake while the Claude app task still runs.
        var warning = !schedule.Enabled && schedule.ImportedFrom is { } from && importer.StillOn(from) ? ClaudeAppImporter.WarningFor(from) : null;
        var last = runs.FirstOrDefault(r => r.State != PromptRunStates.Skipped);
        var hint = last is null ? null : PromptRunRules.EnvironmentHint(schedule.Id, last.Summary, ReadLogStart(last.LogPath));
        return new Entry(schedule, runs, schedule.Enabled ? PromptScheduleJobs.NextRun(schedule, now, zone) : null) { Warning = warning, EnvironmentHint = hint };
    }

    /// <summary>The first part of a run's log, or null when there is none or it cannot be read.</summary>
    private static string? ReadLogStart(string? path)
    {
        try
        {
            if (path is null || !File.Exists(path))
            {
                return null;
            }

            using var reader = new StreamReader(path);
            var buffer = new char[LogLimit];
            var read = reader.ReadBlock(buffer, 0, buffer.Length);
            return new string(buffer, 0, read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private sealed record Entry(PromptSchedule Schedule, IReadOnlyList<PromptRun> Runs, DateTimeOffset? Next)
    {
        public string? Warning { get; init; }

        public string? EnvironmentHint { get; init; }

        // A skipped start is not the last run: the run it overlapped may still be going.
        public PromptRun? Last => Runs.FirstOrDefault(r => r.State != PromptRunStates.Skipped);

        public bool NeedsLook => Last is { NeedsLook: true };

        public object View(bool withRuns)
        {
            var s = Schedule;
            var last7 = Runs.Take(LastRuns).Reverse().Select(r => r.NeedsLook && r.State == PromptRunStates.Done ? PromptRunStates.Stopped : r.State).ToList();
            while (last7.Count < LastRuns)
            {
                last7.Insert(0, "none");
            }

            return new
            {
                id = s.Id,
                name = s.Name,
                prompt = s.Prompt,
                repeat = s.Repeat,
                at = s.At,
                date = s.Date,
                when = s.When,
                trigger = s.IsEvent ? "event" : s.IsOnce ? "once" : "schedule",
                kind = s.Kind,
                everyMinutes = s.EveryMinutes,
                why = s.Why,
                nextStep = s.NextStep,
                eventKind = s.EventKind,
                eventLabel = s.EventLabel,
                eventSource = s.EventSource,
                eventReason = s.EventReason,
                ranAt = s.RanAt,
                expiresAt = s.IsOnce && s.RanAt is { } ran ? ran + PromptScheduleStore.OnceExpiry : (DateTimeOffset?)null,
                model = s.Model,
                timeLimitMinutes = s.TimeLimitMinutes,
                mcpServers = s.McpServers,
                extraWriteFolders = s.ExtraWriteFolders,
                allowedCommands = s.AllowedCommands,
                passEnvironment = s.PassEnvironment,
                environmentHint = EnvironmentHint,
                enabled = s.Enabled,
                importedFrom = s.ImportedFrom,
                claudeAppWarning = Warning,
                createdAt = s.CreatedAt,
                updatedAt = s.UpdatedAt,
                nextRun = Next,
                needsLook = NeedsLook,
                running = Last is { State: PromptRunStates.Running },
                lastRun = Last is null ? null : RunView(Last),
                last7,
                runs = withRuns ? Runs.Select(RunView).ToList() : null,
            };
        }

        private static object RunView(PromptRun r) => new
        {
            id = r.Id,
            state = r.State,
            startedAt = r.StartedAt,
            finishedAt = r.FinishedAt,
            summary = r.Summary,
            firstLine = PromptRunRules.FirstLine(r.Summary),
            costUsd = r.CostUsd,
            scheduled = r.Scheduled,
            needsLook = r.NeedsLook,
            hasLog = r.LogPath is not null,
        };
    }
}
