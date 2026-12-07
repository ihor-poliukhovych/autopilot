using System.Text.Json;
using System.Text.Json.Nodes;

namespace Autopilot.Core.Workspace;

/// <summary>
/// The warning of a project that was added without a passing build and test (task 644). It is kept in the project's
/// registry settings as <c>{"setupWarning":{"task":N}}</c>, N being the local task "Set up build and test". The pool
/// starts no other task of the project while the warning is on; it goes off when that task is closed (merged) or a
/// person turns it off.
/// </summary>
public static class SetupWarning
{
    public const string TaskTitle = "Set up build and test";
    private const string Key = "setupWarning";

    /// <summary>The registry settings of a project added with the warning, N being the setup task.</summary>
    public static string SettingsJson(int taskNumber) =>
        new JsonObject { [Key] = new JsonObject { ["task"] = taskNumber } }.ToJsonString();

    /// <summary>The setup task the warning names, or null when the project has no warning (or it was turned off).</summary>
    public static int? TaskOf(ProjectRecord project)
    {
        try
        {
            using var doc = JsonDocument.Parse(project.SettingsJson);
            return doc.RootElement.TryGetProperty(Key, out var warning)
                && warning.ValueKind == JsonValueKind.Object
                && warning.TryGetProperty("task", out var task)
                && task.TryGetInt32(out var number)
                ? number
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The setup task while the warning is on: the warning exists and its task is still open. Null otherwise.</summary>
    public static int? ActiveTask(Workspace workspace, ProjectRecord project)
    {
        if (TaskOf(project) is not { } number)
        {
            return null;
        }

        var task = new Autopilot.Core.Tasks.LocalTaskService(workspace, project.Key).Get(number);
        return task is { Closed: false } ? number : null;
    }

    /// <summary>Removes the warning from the project's settings. Other settings stay.</summary>
    public static ProjectRecord TurnOff(ProjectRegistry registry, string key)
    {
        var project = registry.Get(key) ?? throw new WorkspaceException($"There is no project \"{key}\".");
        var settings = JsonNode.Parse(project.SettingsJson) as JsonObject ?? [];
        settings.Remove(Key);
        return registry.Update(key, new ProjectUpdate(SettingsJson: settings.ToJsonString()));
    }
}
