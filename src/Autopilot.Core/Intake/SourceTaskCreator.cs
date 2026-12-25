using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Intake;

/// <summary>
/// In a project with the HTTP task source (ADR 0261) no task exists only in Autopilot: a task created here (<c>task add</c>, the UI,
/// a follow-up) is created in the source through <c>POST /projects/{project}/tasks</c>, or the create is refused with the source's
/// address when the source does not offer that call. The task then reaches this project through the normal import once the source
/// offers it as ready.
/// </summary>
public static class SourceTaskCreator
{
    /// <summary>The project's <c>intake.http</c> settings when the source is in use, or null (the settings cannot be read, or the intake is off or incomplete).</summary>
    public static HttpIntakeConfig? ActiveFor(LocalTaskService tasks) => TryRead(tasks, out var http) ? http : null;

    /// <summary>As <see cref="ActiveFor"/>, but false when the project's settings cannot be read, so a caller can tell that from "off".</summary>
    public static bool TryRead(LocalTaskService tasks, out HttpIntakeConfig? active)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        active = null;
        if (new ProjectRegistry(tasks.Workspace).Get(tasks.ProjectKey) is not { } project)
        {
            return true;
        }

        try
        {
            var http = ConfigLoader.Load(project.RepositoryFolder, tasks.Workspace.ProjectFolder(project.Key)).Intake.Http;
            active = http.IsComplete ? http : null;
            return true;
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The source id of a local task that came from the source, for the <c>parent</c> of a new task; null for any other task.</summary>
    public static SourceParent? ParentOf(LocalTask? parent) =>
        parent is not null && HttpEventRelay.SourceIdOf(parent.ExternalId) is { } id ? new SourceParent(id, parent.Title) : null;

    /// <summary>The new task from the text of a local form: the story is the body, the acceptance tests of the text are the numbered list.</summary>
    public static SourceNewTask NewTask(string title, string? text, SourceParent? parent, string? reason)
    {
        var (story, items) = AcceptanceTestsSection.Parse(text);
        var acceptance = items.Select((item, index) => new SourceAcceptance { Number = index + 1, Text = item }).ToList();
        return new SourceNewTask(title.Trim(), string.IsNullOrWhiteSpace(story) ? null : story.Trim(), acceptance, parent, reason);
    }

    /// <summary>
    /// Creates the task in the source. Throws a <see cref="WorkspaceException"/> that names the source's address when the source does not
    /// offer the call or cannot be reached; nothing is created in Autopilot in either case.
    /// </summary>
    public static async Task<SourceCreateResult> CreateAsync(HttpIntakeConfig http, SourceNewTask task, CancellationToken ct, HttpTaskSourceClient? client = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        var address = http.Url!.Trim();
        try
        {
            var result = await (client ?? HttpTaskSourceClient.Create(http)).CreateTaskAsync(task, ct).ConfigureAwait(false);
            return result.Offered
                ? result
                : throw new WorkspaceException($"The task source at {address} does not offer task creation (POST /projects/{http.Project?.Trim()}/tasks), so the task was not created. Create it in the source.");
        }
        catch (Exception ex) when (ex is IntakeReadException or InvalidOperationException or HttpRequestException or JsonException
            or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new WorkspaceException($"The task source at {address} did not take the task: {ex.Message} Nothing was created.");
        }
    }

    /// <summary>One sentence for the person after a create: where the task was made and, when the source says so, its link.</summary>
    public static string Describe(HttpIntakeConfig http, SourceCreateResult result) =>
        $"Created in the task source at {http.Url!.Trim()}" + (string.IsNullOrWhiteSpace(result.Url) ? string.Empty : $": {result.Url}")
        + ". It appears here once the source offers it as ready.";
}
