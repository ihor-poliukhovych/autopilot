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

    /// <summary>The command a project added without a passing build and test starts with until its setup task has set up the real one.</summary>
    public const string NotSetUpCommand = "echo Build and test are not set up yet: merge the task Set up build and test, or turn the setup warning off. 1>&2 && exit 1";

    public static string SetupTaskBody(string baseBranch, string stack) =>
        $"The project was added without a passing build and test. {stack}{Environment.NewLine}{Environment.NewLine}"
        + $"Do: set up the build and the tests of this repository on the base branch ({baseBranch}) so that both pass, and put the commands in the project settings (Build and test). Add the smallest working project and one test if the repository has none. Until this task is merged, or the setup warning is turned off on the Pool page, the pool starts no other task of this project.";

    /// <summary>
    /// Creates the first local task once (an existing one with the title is reused, closed or not) and records the warning
    /// that names it. The wizard and <c>project add --without-build</c> both call this.
    /// </summary>
    public static async Task<ProjectRecord> EnsureAsync(ProjectRegistry registry, ProjectRecord record, CancellationToken ct)
    {
        var tasks = new Autopilot.Core.Tasks.LocalTaskService(registry.Workspace, record.Key);
        var number = tasks.List(includeClosed: true).FirstOrDefault(t => t.Title == TaskTitle)?.Number;
        if (number is null)
        {
            var stack = await StackTextAsync(record.RepositoryFolder, ct).ConfigureAwait(false);
            number = tasks.Add(TaskTitle, SetupTaskBody(record.BaseBranch, stack), ["onboarding"], "autopilot").Number;
        }

        return registry.Update(record.Key, new ProjectUpdate(SettingsJson: SettingsJson(number.Value)));
    }

    private static async Task<string> StackTextAsync(string folder, CancellationToken ct)
    {
        try
        {
            var analysis = (await Autopilot.Core.Analysis.ProjectProposal.DetectAsync(folder, ct).ConfigureAwait(false)).Analysis;
            return analysis.Stacks.Count == 0
                ? "No stack was detected (the repository may be empty)."
                : "Detected stack: " + string.Join(", ", analysis.Stacks.Select(s => s.Kind + (!string.IsNullOrEmpty(s.Path) && s.Path != "." ? $" ({s.Path})" : string.Empty))) + ".";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return "The stack could not be detected.";
        }
    }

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
