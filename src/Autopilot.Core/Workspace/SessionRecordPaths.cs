using System.Text.Json;
using System.Text.Json.Nodes;

namespace Autopilot.Core.Workspace;

/// <summary>
/// What Core knows about the records of stored Claude Code sessions (ADR 0287): where they are, and that each may name a
/// run folder, which moves with its project.
/// </summary>
public static class SessionRecordPaths
{
    public const string FolderName = "claude-sessions";

    /// <summary>The property of a record that names the run folder whose checkpoint may resume the session.</summary>
    private const string RunFolderProperty = "CheckpointFolder";

    /// <summary>Points the records of run folders inside <paramref name="oldFolder"/> to <paramref name="newFolder"/>. Never throws.</summary>
    public static void Move(string workspaceRoot, string oldFolder, string newFolder)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        try
        {
            var records = Path.Combine(workspaceRoot, FolderName);
            foreach (var file in Directory.Exists(records) ? Directory.GetFiles(records, "*.json") : [])
            {
                try
                {
                    if (JsonNode.Parse(File.ReadAllText(file)) is JsonObject record
                        && record[RunFolderProperty]?.GetValue<string>() is { } folder
                        && folder.StartsWith(oldFolder + Path.DirectorySeparatorChar, comparison))
                    {
                        record[RunFolderProperty] = newFolder + folder[oldFolder.Length..];
                        File.WriteAllText(file + ".tmp", record.ToJsonString());
                        File.Move(file + ".tmp", file, overwrite: true);
                    }
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    // The record keeps the old folder, which is gone now, so a sweep keeps its session.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The same: nothing is deleted for a folder that is gone.
        }
    }
}
