using System.Text.Json;

namespace Autopilot.Core.Workspace;

/// <summary>
/// The result of the last <c>autopilot doctor</c> run of a project: when it ran and how many checks failed.
/// It lives in the project's workspace folder; the setup checklist item "Doctor passes" reads it.
/// </summary>
public sealed record DoctorLastRun(DateTimeOffset At, int Failed)
{
    public const string FileName = "doctor-last-run.json";

    private static string PathOf(Workspace workspace, string projectKey) => Path.Combine(workspace.ProjectFolder(projectKey), FileName);

    /// <summary>Saves the result. A folder that cannot be written is not an error: doctor's own result matters more.</summary>
    public static void Save(Workspace workspace, string projectKey, DoctorLastRun run)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        try
        {
            Directory.CreateDirectory(workspace.ProjectFolder(projectKey));
            File.WriteAllText(PathOf(workspace, projectKey), JsonSerializer.Serialize(run));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Doctor's own result matters more than its saved copy (see the summary above).
        }
    }

    /// <summary>The saved result, or null when doctor never ran for the project (or the file cannot be read).</summary>
    public static DoctorLastRun? Load(Workspace workspace, string projectKey)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        try
        {
            var path = PathOf(workspace, projectKey);
            return File.Exists(path) ? JsonSerializer.Deserialize<DoctorLastRun>(File.ReadAllText(path)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
