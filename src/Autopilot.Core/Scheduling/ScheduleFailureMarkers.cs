using System.Text.Json;

namespace Autopilot.Core.Scheduling;

/// <summary>Why a scheduled run could not even start: when, which build, and the message (task 697).</summary>
public sealed record ScheduleFailure(DateTimeOffset At, string Version, string Message);

/// <summary>
/// A small file per prompt schedule, <c>schedules/&lt;project&gt;/&lt;id&gt;.last-failure.json</c> in the workspace folder, written by a
/// scheduled run that failed before it could record a run (the workspace is newer than this build, the database does not open).
/// It does not use the database, because the database is what failed. The next run that gets as far as opening the workspace
/// removes it.
/// </summary>
public static class ScheduleFailureMarkers
{
    public const string Suffix = ".last-failure.json";

    /// <summary>The ids of the night-plan jobs. They start with an underscore, which no prompt schedule id can (ADR 0208).</summary>
    public const string PoolJob = "_pool";

    public const string ResumeJob = "_resume";

    public const string CatchUpJob = "_catch-up";

    public const string KeeperJob = "_keeper";

    /// <summary>The name a person reads for a marker's job id: the night-plan jobs by name, a prompt schedule by its id.</summary>
    public static string DisplayName(string id) => id switch
    {
        PoolJob => "night pool run",
        ResumeJob => "usage-limit resume start",
        CatchUpJob => "night catch-up",
        KeeperJob => "knowledge keeper",
        _ => "schedule " + id,
    };

    public static bool IsNightJob(string id) => id.StartsWith('_');

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string FolderFor(string workspaceRoot, string projectKey) => Path.Combine(workspaceRoot, "schedules", projectKey);

    public static string PathFor(string workspaceRoot, string projectKey, string scheduleId) =>
        Path.Combine(FolderFor(workspaceRoot, projectKey), scheduleId + Suffix);

    /// <summary>Writes the marker. Never throws: a marker that cannot be written must not hide the failure it describes.</summary>
    public static void Write(string workspaceRoot, string projectKey, string scheduleId, ScheduleFailure failure)
    {
        try
        {
            var path = PathFor(workspaceRoot, projectKey, scheduleId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(failure, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Nothing more can be done from a run that cannot write its own workspace.
        }
    }

    public static ScheduleFailure? Read(string workspaceRoot, string projectKey, string scheduleId) => ReadFile(PathFor(workspaceRoot, projectKey, scheduleId));

    /// <summary>The markers of a project, by schedule id.</summary>
    public static IReadOnlyDictionary<string, ScheduleFailure> ReadAll(string workspaceRoot, string projectKey)
    {
        var folder = FolderFor(workspaceRoot, projectKey);
        var found = new SortedDictionary<string, ScheduleFailure>(StringComparer.Ordinal);
        if (!Directory.Exists(folder))
        {
            return found;
        }

        foreach (var file in Directory.EnumerateFiles(folder, "*" + Suffix))
        {
            if (ReadFile(file) is { } failure)
            {
                var name = Path.GetFileName(file);
                found[name[..^Suffix.Length]] = failure;
            }
        }

        return found;
    }

    public static void Clear(string workspaceRoot, string projectKey, string scheduleId)
    {
        try
        {
            File.Delete(PathFor(workspaceRoot, projectKey, scheduleId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A marker that stays is shown again; it is cleared by the next run.
        }
    }

    private static ScheduleFailure? ReadFile(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<ScheduleFailure>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
