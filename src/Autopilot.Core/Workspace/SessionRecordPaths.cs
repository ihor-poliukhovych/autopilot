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

    /// <summary>
    /// Deletes the recorded sessions whose run folder lies inside <paramref name="folder"/> (a project's workspace folder being
    /// removed with its data): the transcript and the session folder in each recorded config folder, then the record. A record
    /// whose session cannot be deleted stays, without its run folder (which is going away), so that the next sweep deletes the
    /// session; its id is in the result. Never throws.
    /// </summary>
    public static IReadOnlyList<string> DeleteInside(string workspaceRoot, string folder)
    {
        var undeleted = new List<string>();
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string prefix = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        try
        {
            var records = Path.Combine(workspaceRoot, FolderName);
            foreach (var file in Directory.Exists(records) ? Directory.GetFiles(records, "*.json") : [])
            {
                try
                {
                    if (!Guid.TryParse(Path.GetFileNameWithoutExtension(file), out var guid)
                        || JsonNode.Parse(File.ReadAllText(file)) is not JsonObject record
                        || record[RunFolderProperty]?.GetValue<string>() is not { } runFolder
                        || !Path.GetFullPath(runFolder).StartsWith(prefix, comparison))
                    {
                        continue;
                    }

                    bool deleted = true;
                    foreach (var config in (record["ConfigFolders"] as JsonArray ?? []).Select(n => n?.GetValue<string>()))
                    {
                        if (config is not null && Path.IsPathFullyQualified(config))
                        {
                            deleted &= DeleteSession(config, guid.ToString());
                        }
                    }

                    if (deleted)
                    {
                        File.Delete(file);
                    }
                    else
                    {
                        undeleted.Add(guid.ToString());
                        record.Remove(RunFolderProperty);
                        File.WriteAllText(file + ".tmp", record.ToJsonString());
                        File.Move(file + ".tmp", file, overwrite: true);
                    }
                }
                catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    // The record stays; a later sweep may still delete the session.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing is deleted when the records cannot be listed.
        }

        return undeleted;
    }

    private static bool DeleteSession(string configFolder, string id)
    {
        bool ok = true;
        string projects = Path.Combine(configFolder, "projects");
        if (!Directory.Exists(projects))
        {
            return true;
        }

        foreach (var slug in Directory.EnumerateDirectories(projects))
        {
            // The transcript and the folder are deleted independently: one failing does not skip the other.
            try
            {
                File.Delete(Path.Combine(slug, id + ".jsonl"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ok = false;
            }

            try
            {
                string session = Path.Combine(slug, id);
                if (Directory.Exists(session) && (File.GetAttributes(session) & FileAttributes.ReparsePoint) == 0)
                {
                    Directory.Delete(session, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ok = false;
            }
        }

        return ok;
    }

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
                catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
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
