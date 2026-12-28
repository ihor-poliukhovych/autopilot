using System.Text.Json;
using Autopilot.Core.Pipeline;

namespace Autopilot.ClaudeCode;

/// <summary>
/// The sessions Autopilot started and has not deleted yet (ADR 0287): one file per session id in the workspace, with the
/// config folders the session is stored in and the processes that use it now. A run writes its record before claude
/// starts, so a session left by a process that was killed hard is found and deleted later. Only a recorded id is ever
/// swept. Nothing here throws for a file problem: it never changes a run's result.
/// </summary>
public sealed class ClaudeSessionRecords(string folder, Func<(int Pid, long StartTicks)>? self = null)
{
    public const string FolderName = "claude-sessions";

    /// <param name="CheckpointFolder">Null for a session the runner made. Else the run folder whose checkpoint may resume it.</param>
    private sealed record Entry(List<string> ConfigFolders, string? CheckpointFolder, List<Owner> Owners);

    private sealed record Owner(int Pid, long StartTicks);

    public string Folder { get; } = folder;

    public bool Has(string sessionId) => File.Exists(PathOf(sessionId));

    /// <summary>Records that this process is about to run the session in <paramref name="configFolder"/>.</summary>
    public void Begin(string sessionId, string configFolder, string? checkpointFolder = null)
    {
        var old = Read(PathOf(sessionId));
        var (pid, ticks) = (self ?? Current)();

        // A session that moved to another sign-in (ADR 0074) has a transcript in both folders.
        var folders = (old?.ConfigFolders ?? []).Append(configFolder).Distinct(StringComparer.Ordinal).ToList();
        Write(sessionId, new Entry(folders, checkpointFolder, [new Owner(pid, ticks)]));
    }

    /// <summary>Adds the claude process of the run: it can outlive an Autopilot process that crashed.</summary>
    public void AddOwner(string sessionId, int pid, long startTicks)
    {
        if (Read(PathOf(sessionId)) is { } entry)
        {
            entry.Owners.Add(new Owner(pid, startTicks));
            Write(sessionId, entry);
        }
    }

    /// <summary>The run of a resumable session is over: it stays until its checkpoint drops it.</summary>
    public void Release(string sessionId)
    {
        if (Read(PathOf(sessionId)) is { } entry)
        {
            Write(sessionId, entry with { Owners = [] });
        }
    }

    /// <summary>Deletes the session in every recorded folder and then its record; what cannot be deleted is tried again by a later sweep.</summary>
    public void Delete(string sessionId, Action<string>? log = null)
    {
        if (Read(PathOf(sessionId)) is not { } entry)
        {
            return;
        }

        bool deleted = true;
        foreach (string configFolder in entry.ConfigFolders.Where(Path.IsPathFullyQualified))
        {
            deleted &= ClaudeSessionCleanup.Delete(configFolder, sessionId, log);
        }

        if (!deleted)
        {
            Write(sessionId, entry with { Owners = [] });
            return;
        }

        try
        {
            File.Delete(PathOf(sessionId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next sweep finds nothing left to delete and removes the record.
        }
    }

    /// <summary>Deletes the recorded sessions that no live process uses and no checkpoint can resume.</summary>
    public void Sweep(Action<string>? log = null)
    {
        string[] files;
        try
        {
            files = Directory.Exists(Folder) ? Directory.GetFiles(Folder, "*.json") : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (string file in files)
        {
            string id = Path.GetFileNameWithoutExtension(file);
            if (Guid.TryParse(id, out _)
                && Read(file) is { } entry
                && !entry.Owners.Any(IsAlive)
                && (entry.CheckpointFolder is null || !CheckpointHolds(entry.CheckpointFolder, id)))
            {
                Delete(id, log);
            }
        }
    }

    /// <summary>True when the checkpoint of <paramref name="runFolder"/> can still resume the session; also when it cannot be read.</summary>
    public static bool CheckpointHolds(string runFolder, string sessionId)
    {
        if (!File.Exists(Path.Combine(runFolder, RunCheckpoint.FileName)))
        {
            return false;
        }

        var checkpoint = RunCheckpoint.LoadAsync(runFolder).GetAwaiter().GetResult();
        return checkpoint is null || string.Equals(checkpoint.Session?.Id, sessionId, StringComparison.Ordinal);
    }

    private static (int, long) Current()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return (process.Id, process.StartTime.ToUniversalTime().Ticks);
    }

    private static bool IsAlive(Owner owner)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(owner.Pid);
            // Linux derives the start time from the boot time, so two reads can differ a little.
            return !process.HasExited && Math.Abs(process.StartTime.ToUniversalTime().Ticks - owner.StartTicks) < TimeSpan.TicksPerSecond * 2;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Another user's process: it cannot be read, so it is not called gone.
            return true;
        }
    }

    private string PathOf(string sessionId) => Path.Combine(Folder, sessionId + ".json");

    private static Entry? Read(string file)
    {
        try
        {
            var entry = File.Exists(file) ? JsonSerializer.Deserialize<Entry>(File.ReadAllText(file)) : null;
            return entry is { ConfigFolders: not null, Owners: not null } ? entry : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // One move, so a kill leaves the old or the new record, never half of one.
    private void Write(string sessionId, Entry entry)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            string temporary = PathOf(sessionId) + "." + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(entry));
            File.Move(temporary, PathOf(sessionId), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without a record the run goes on; only the later sweep cannot find this session.
        }
    }
}
