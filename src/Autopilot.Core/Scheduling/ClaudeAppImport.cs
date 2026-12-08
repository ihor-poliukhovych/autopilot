using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Scheduling;

/// <summary>What a cron expression of a Claude app task maps to: a repeat and a time of day, or the reason it cannot.</summary>
public sealed record CronMapResult(string? Repeat, string? At, string? Reason)
{
    public bool Ok => Repeat is not null;

    /// <summary>"weekdays 09:04", "mon 08:00".</summary>
    public string Description => Ok ? $"{Repeat} {At}" : string.Empty;
}

/// <summary>Maps the cron forms that Autopilot can run: <c>m h * * *</c>, <c>m h * * 1-5</c> and <c>m h * * d[,d]</c>.</summary>
public static class CronMapping
{
    private static readonly string[] DayNames = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];

    public static CronMapResult Map(string? cron)
    {
        if (string.IsNullOrWhiteSpace(cron))
        {
            return Refuse("it has no cron expression");
        }

        var fields = cron.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 5)
        {
            return Refuse($"the cron expression \"{cron.Trim()}\" has {fields.Length} fields, not 5");
        }

        if (!int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var minute) || minute > 59
            || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var hour) || hour > 23)
        {
            return Refuse($"it does not run at one fixed time of day (minute \"{fields[0]}\", hour \"{fields[1]}\")");
        }

        if (fields[2] != "*" || fields[3] != "*")
        {
            return Refuse($"it runs on a date or month (\"{fields[2]} {fields[3]}\"), such as a one-time task");
        }

        var at = $"{hour:D2}:{minute:D2}";
        var dow = fields[4];
        if (dow == "*")
        {
            return new CronMapResult(ScheduleRepeats.Daily, at, null);
        }

        if (dow == "1-5")
        {
            return new CronMapResult(ScheduleRepeats.Weekdays, at, null);
        }

        var days = new List<string>();
        foreach (var part in dow.Split(','))
        {
            if (part.Length != 1 || part[0] is < '0' or > '7')
            {
                return Refuse($"the days \"{dow}\" are not every day, 1-5 or a list of single days");
            }

            days.Add(DayNames[(part[0] - '0') % 7]);
        }

        var repeat = ScheduleRepeats.Normalize(string.Join(',', days));
        repeat = repeat switch
        {
            "mon,tue,wed,thu,fri" => ScheduleRepeats.Weekdays,
            "mon,tue,wed,thu,fri,sat,sun" => ScheduleRepeats.Daily,
            _ => repeat,
        };
        return new CronMapResult(repeat, at, null);
    }

    private static CronMapResult Refuse(string reason) => new(null, null, reason);
}

/// <summary>A Claude app task's SKILL.md: front matter <c>name</c> and <c>description</c>, then the prompt.</summary>
public sealed record SkillFile(string? Name, string? Description, string Prompt)
{
    /// <summary>Reads the front matter between the two <c>---</c> lines; the rest is the prompt, unchanged but for the break after the closing line.</summary>
    public static SkillFile Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var content = text.TrimStart('\uFEFF');
        var lines = content.Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---")
        {
            return new SkillFile(null, null, content);
        }

        string? name = null;
        string? description = null;
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.Trim() == "---")
            {
                return new SkillFile(name, description, string.Join('\n', lines.Skip(i + 1)).TrimStart('\r', '\n'));
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            {
                value = value[1..^1];
            }

            if (key.Equals("name", StringComparison.OrdinalIgnoreCase))
            {
                name = value;
            }
            else if (key.Equals("description", StringComparison.OrdinalIgnoreCase))
            {
                description = value;
            }
        }

        // No closing line: not front matter.
        return new SkillFile(null, null, content);
    }
}

/// <summary>One past run of a Claude app task as its export lists it. Every field may be missing.</summary>
public sealed record MirrorRun(string? Status, DateTimeOffset? StartedAt, string? Summary, string? Error)
{
    /// <summary>"succeeded" and "running" are fine; any other status, or an error text, needs a look.</summary>
    public bool NeedsLook => !string.IsNullOrWhiteSpace(Error)
        || (Status is not null && !Status.Equals("succeeded", StringComparison.OrdinalIgnoreCase) && !Status.Equals("running", StringComparison.OrdinalIgnoreCase));
}

/// <summary>One Claude app task for the read-only list on the Automations tab. A field the export lacks is null.</summary>
public sealed record MirrorTask(string TaskId, string Name, string? Schedule, string? Cron, bool Enabled, DateTimeOffset? NextRunAt, DateTimeOffset? LastRunAt, int? TotalRuns, IReadOnlyList<MirrorRun> Runs, string? LastSummary);

/// <summary>The read-only mirror: the tasks of the export, when it was made, and whether it is old.</summary>
public sealed record ClaudeAppMirror(DateTimeOffset? ExportedAt, bool ExportedAtFromFile, bool Stale, IReadOnlyList<MirrorTask> Tasks)
{
    public static ClaudeAppMirror Empty { get; } = new(null, false, false, []);
}

/// <summary>One Claude app task as the import checklist shows it.</summary>
public sealed record ImportCandidate(string TaskId, string Name, string? Repeat, string? At, string? CannotImport, bool Ticked, bool Imported, IReadOnlyList<string> ExtraWriteFolders, string Prompt)
{
    public bool Importable => CannotImport is null;

    /// <summary>"weekdays 09:04", or empty when it cannot be imported.</summary>
    public string When => Repeat is null ? string.Empty : $"{Repeat} {At}";
}

/// <summary>
/// The one-time copy of Claude app scheduled tasks into schedules (task 585). Reads <c>&lt;tasks folder&gt;\&lt;id&gt;\SKILL.md</c> and the
/// <c>.claude/autopilot-runs/automations.json</c> of the repository. Imported schedules start off.
/// </summary>
public sealed partial class ClaudeAppImporter(string tasksFolder, string repositoryFolder)
{
    /// <summary>The task that only fed the old site's export: offered, but not ticked.</summary>
    public const string ExportTaskId = "automations-export";

    private sealed record AppTask(string TaskId, string Title, string? Cron, bool Enabled);

    public static string DefaultTasksFolder() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "scheduled-tasks");

    public static string WarningFor(string taskId) => $"The Claude app task {taskId} is still on; turn it off there first or it runs twice.";

    private string AutomationsFile => Path.Combine(repositoryFolder, ".claude", "autopilot-runs", "automations.json");

    private List<AppTask> ReadTasks()
    {
        var tasks = new List<AppTask>();
        try
        {
            if (!File.Exists(AutomationsFile))
            {
                return tasks;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(AutomationsFile));
            if (!doc.RootElement.TryGetProperty("tasks", out var array) || array.ValueKind != JsonValueKind.Array)
            {
                return tasks;
            }

            foreach (var item in array.EnumerateArray())
            {
                var id = Text(item, "taskId");
                if (id is null)
                {
                    continue;
                }

                tasks.Add(new AppTask(id, Text(item, "title") ?? id, Text(item, "cronExpression"),
                    item.TryGetProperty("enabled", out var on) && on.ValueKind == JsonValueKind.True));
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            tasks.Clear();
        }

        return tasks;
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;


    /// <summary>An export older than this is shown with a note.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromDays(2);

    /// <summary>How many past runs of a task the mirror keeps.</summary>
    public const int MirrorRuns = 10;

    private static readonly string[] ExportedAtNames = ["exportedAt", "exported_at", "generatedAt", "generated_at", "exportedOn", "updatedAt"];
    private static readonly string[] RunsNames = ["runs", "recentRuns", "history"];
    private static readonly string[] SummaryNames = ["summary", "lastSummary", "result"];
    private static readonly string[] StartedNames = ["startedAt", "started", "startTime", "time", "lastActivityAt"];

    /// <summary>
    /// The Claude app tasks of automations.json for the read-only list, without the ones imported already. Reads only: the file is never written.
    /// Field names are read tolerantly and every one is optional; without an <c>exportedAt</c> the file's modified time stands in for it.
    /// </summary>
    public ClaudeAppMirror Mirror(PromptScheduleStore store, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(store);
        try
        {
            if (!File.Exists(AutomationsFile))
            {
                return ClaudeAppMirror.Empty;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(AutomationsFile));
            var root = doc.RootElement;
            var exported = root.ValueKind == JsonValueKind.Object ? FirstTime(root, ExportedAtNames) : null;
            var fromFile = exported is null;
            exported ??= new DateTimeOffset(File.GetLastWriteTimeUtc(AutomationsFile), TimeSpan.Zero);
            var existing = store.List();
            var tasks = new List<MirrorTask>();
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("tasks", out var array) && array.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in array.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object))
                {
                    var id = Text(item, "taskId");
                    if (id is null || existing.Any(s => s.ImportedFrom == id || s.Id == id))
                    {
                        continue;
                    }

                    var runs = MirrorRunsOf(item);
                    tasks.Add(new MirrorTask(id, Text(item, "title") ?? id, Text(item, "schedule"), Text(item, "cronExpression"),
                        item.TryGetProperty("enabled", out var on) && on.ValueKind == JsonValueKind.True,
                        FirstTime(item, ["nextRunAt", "nextRun"]), FirstTime(item, ["lastRunAt", "lastRun"]) ?? runs.FirstOrDefault()?.StartedAt,
                        item.TryGetProperty("totalRuns", out var total) && total.ValueKind == JsonValueKind.Number && total.TryGetInt32(out var n) ? n : null,
                        runs, FirstText(item, SummaryNames) ?? runs.Select(r => r.Summary).FirstOrDefault(t => t is not null)));
                }
            }

            return new ClaudeAppMirror(exported, fromFile, now - exported.Value > StaleAfter, tasks);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return ClaudeAppMirror.Empty;
        }
    }

    /// <summary>The last runs, newest first (by start time when it is there, else the export's own order, which is newest first).</summary>
    private static List<MirrorRun> MirrorRunsOf(JsonElement task)
    {
        foreach (var name in RunsNames)
        {
            if (!task.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var runs = array.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.Object)
                .Select(r => new MirrorRun(Text(r, "status") ?? Text(r, "state"), FirstTime(r, StartedNames), FirstText(r, SummaryNames), Text(r, "error")))
                .ToList();
            return [.. (runs.All(r => r.StartedAt is not null) ? runs.OrderByDescending(r => r.StartedAt) : runs.AsEnumerable()).Take(MirrorRuns)];
        }

        return [];
    }

    private static string? FirstText(JsonElement item, string[] names) =>
        names.Select(n => Text(item, n)).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));

    /// <summary>The first of the names that holds a time: an ISO text, or a number of Unix seconds or milliseconds.</summary>
    private static DateTimeOffset? FirstTime(JsonElement item, string[] names)
    {
        foreach (var name in names)
        {
            if (!item.TryGetProperty(name, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            {
                return parsed;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number > 0)
            {
                return number > 100_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(number) : DateTimeOffset.FromUnixTimeSeconds(number);
            }
        }

        return null;
    }

    /// <summary>True when the task is still on in the Claude app, as automations.json says.</summary>
    public bool StillOn(string taskId) => ReadTasks().Any(t => t.TaskId == taskId && t.Enabled);

    /// <summary>
    /// The tasks that are on in automations.json: the ones that map to a repeat, and the ones that cannot be imported with the reason.
    /// A task that is off in the Claude app, or not in automations.json, is not listed.
    /// </summary>
    public IReadOnlyList<ImportCandidate> Candidates(PromptScheduleStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var existing = store.List();
        var result = new List<ImportCandidate>();
        foreach (var task in ReadTasks().Where(t => t.Enabled))
        {
            var imported = existing.Any(s => s.ImportedFrom == task.TaskId || s.Id == task.TaskId);
            var map = CronMapping.Map(task.Cron);
            var skill = ReadSkill(task.TaskId);
            string? refusal = null;
            if (!map.Ok)
            {
                refusal = map.Reason;
            }
            else if (skill is null || string.IsNullOrWhiteSpace(skill.Prompt))
            {
                refusal = "it has no SKILL.md with a prompt in the Claude app's scheduled-tasks folder";
            }
            else if (!PromptScheduleStore.IsValidId(task.TaskId))
            {
                refusal = "its id is not a slug (lower-case letters, digits and '-')";
            }

            var prompt = skill?.Prompt ?? string.Empty;
            result.Add(new ImportCandidate(task.TaskId, task.Title, map.Repeat, map.At, refusal, refusal is null && !imported && task.TaskId != ExportTaskId, imported,
                refusal is null ? WriteFolders(prompt, repositoryFolder) : [], prompt));
        }

        return result;
    }

    /// <summary>The tasks still to be offered: importable and not imported yet.</summary>
    public IReadOnlyList<ImportCandidate> Pending(PromptScheduleStore store) => [.. Candidates(store).Where(c => c.Importable && !c.Imported)];

    private SkillFile? ReadSkill(string taskId)
    {
        try
        {
            var file = Path.Combine(tasksFolder, taskId, "SKILL.md");
            return File.Exists(file) ? SkillFile.Parse(File.ReadAllText(file)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Creates the chosen tasks as schedules that are off (<paramref name="taskIds"/> null means the ticked ones). A task that is
    /// imported already is skipped, so a second import creates nothing. With <paramref name="dryRun"/> nothing is stored.
    /// </summary>
    public IReadOnlyList<PromptSchedule> Import(PromptScheduleStore store, IEnumerable<string>? taskIds, bool dryRun)
    {
        ArgumentNullException.ThrowIfNull(store);
        var wanted = taskIds?.ToHashSet(StringComparer.Ordinal);
        var created = new List<PromptSchedule>();
        foreach (var c in Candidates(store).Where(c => c.Importable && !c.Imported && (wanted is null ? c.Ticked : wanted.Contains(c.TaskId))))
        {
            var schedule = new PromptSchedule(c.TaskId, c.Name, c.Prompt, c.Repeat!, c.At!)
            {
                ExtraWriteFolders = c.ExtraWriteFolders,
                ImportedFrom = c.TaskId,
                Enabled = false,
            };
            created.Add(dryRun ? PromptScheduleStore.Validate(schedule) : store.Add(schedule));
        }

        return created;
    }

    [GeneratedRegex(@"[A-Za-z]:[\\/][^\s""'`<>|*?()\[\]{},;]*")]
    private static partial Regex DrivePath();

    /// <summary>
    /// The absolute folders a prompt names (<c>X:\...</c>) that are outside the repository: a path that ends in a file under a folder
    /// stands for that folder. A folder inside another listed folder is left out.
    /// </summary>
    public static IReadOnlyList<string> WriteFolders(string prompt, string repositoryFolder)
    {
        var repo = TrimEnd(repositoryFolder);
        var folders = new List<string>();
        foreach (Match match in DrivePath().Matches(prompt ?? string.Empty))
        {
            var path = TrimEnd(match.Value.TrimEnd('.', ':', '\\', '/'));
            if (path.Length <= 3)
            {
                continue; // a drive root
            }

            var last = path[(path.LastIndexOfAny(['\\', '/']) + 1)..];
            if (last.Contains('.', StringComparison.Ordinal) && !last.StartsWith('.') && !last.EndsWith('.'))
            {
                path = TrimEnd(path[..path.LastIndexOfAny(['\\', '/'])]);
            }

            if (path.Length <= 3 || IsInside(path, repo) || folders.Any(f => f.Equals(path, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            folders.Add(path);
        }

        return [.. folders.Where(f => !folders.Any(o => !ReferenceEquals(o, f) && !o.Equals(f, StringComparison.OrdinalIgnoreCase) && IsInside(f, o)))];
    }

    private static string TrimEnd(string path) => path.TrimEnd('\\', '/');

    private static bool IsInside(string path, string folder)
    {
        var a = path.Replace('/', '\\');
        var b = folder.Replace('/', '\\');
        return a.Equals(b, StringComparison.OrdinalIgnoreCase) || a.StartsWith(b + "\\", StringComparison.OrdinalIgnoreCase);
    }
}
