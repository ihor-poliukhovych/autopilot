using System.Text.Json.Nodes;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Settings;

/// <summary>
/// Moves the old per-project key <c>pool.master.answerHumanQuestions</c> to the one workspace switch of Autopilot
/// mode (D-038). The pool runs it when it starts: a newer pool reads the workspace switch, so the key in the file
/// is no longer needed. An older pool binary reads only the file, which is why the web UI does not move it.
/// </summary>
public static class AutopilotModeMigration
{
    /// <summary>
    /// When the file holds the old key: sets the workspace switch to its value if the switch was never set, and
    /// removes the key from the file. Returns the value found, or null when the file had no such key.
    /// </summary>
    public static bool? MoveToWorkspace(WorkspaceSettings workspace, string settingsFile)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var found = RemoveKey(settingsFile);
        if (found is { } value && workspace.AutopilotModeValue() is null)
        {
            workspace.SetAutopilotMode(value);
        }

        return found;
    }

    /// <summary>Removes the old key from one autopilot.json and returns its value; null (and the file unchanged) when it is not there.</summary>
    public static bool? RemoveKey(string settingsFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsFile);
        if (!File.Exists(settingsFile))
        {
            return null;
        }

        var text = File.ReadAllText(settingsFile);
        if (JsonNode.Parse(text, documentOptions: new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }) is not JsonObject root
            || Child(root, "pool") is not JsonObject pool
            || Child(pool, "master") is not JsonObject master
            || master.FirstOrDefault(p => string.Equals(p.Key, "answerHumanQuestions", StringComparison.OrdinalIgnoreCase)) is not { Key: { } key } entry)
        {
            return null;
        }

        var value = entry.Value is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        master.Remove(key);
        Autopilot.Core.Workspace.WorkspaceHistory.WriteSettings(settingsFile, root.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }) + Environment.NewLine);
        return value;
    }

    private static JsonNode? Child(JsonObject parent, string name) =>
        parent.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
}
