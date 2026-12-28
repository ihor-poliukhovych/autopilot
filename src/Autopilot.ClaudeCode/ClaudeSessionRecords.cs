using System.Collections.Concurrent;
using System.Text.Json;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Workspace;

namespace Autopilot.ClaudeCode;

/// <summary>
/// The sessions Autopilot started and has not deleted yet (ADR 0287): one file per session id in the workspace, with the
/// config folders the session is stored in and the processes that use it now. A run writes its record before claude
/// starts, so a session left by a process that was killed hard is found and deleted later. Only a recorded id is ever
/// swept. Nothing here throws for a file problem: it never changes a run's result.
/// </summary>
public sealed class ClaudeSessionRecords(string folder, Func<(int Pid, string? Identity)>? self = null)
{
    public const string FolderName = SessionRecordPaths.FolderName;

    /// <summary>A sweep leaves a session whose transcript is younger than this: a person may have resumed it by hand.</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromMinutes(60);

    // One line per failure and process, however often a sweep meets it again.
    private static readonly ConcurrentDictionary<string, bool> Logged = new(StringComparer.Ordinal);

    /// <param name="CheckpointFolder">Null for a session the runner made. Else the run folder whose checkpoint may resume it.</param>
    private sealed record Entry(List<string> ConfigFolders, string? CheckpointFolder, List<Owner> Owners);

    /// <param name="Identity">What tells this process from a later one with the same id (see <see cref="IdentityOf"/>); null when nothing does.</param>
    private sealed record Owner(int Pid, string? Identity);

    public string Folder { get; } = folder;

    public bool Has(string sessionId) => File.Exists(PathOf(sessionId));

    /// <summary>Records that this process is about to run the session in <paramref name="configFolder"/>.</summary>
    public void Begin(string sessionId, string configFolder, string? checkpointFolder = null)
    {
        var old = Read(PathOf(sessionId));
        var (pid, identity) = (self ?? Current)();

        // A session that moved to another sign-in (ADR 0074) has a transcript in both folders.
        var folders = (old?.ConfigFolders ?? []).Append(configFolder).Distinct(StringComparer.Ordinal).ToList();
        Write(sessionId, new Entry(folders, checkpointFolder, [new Owner(pid, identity)]));
    }

    /// <summary>Adds the claude process of the run: it can outlive an Autopilot process that crashed.</summary>
    public void AddOwner(string sessionId, int pid)
    {
        if (Read(PathOf(sessionId)) is { } entry)
        {
            entry.Owners.Add(new Owner(pid, IdentityOf(pid)));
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

    /// <summary>
    /// Deletes the session in every recorded folder and then its record; what cannot be deleted keeps the record for a
    /// later sweep. False when there is no record that can be read: then nothing was tried.
    /// </summary>
    public bool Delete(string sessionId, Action<string>? log = null, Action<int>? pause = null, int attempts = ClaudeSessionCleanup.Attempts)
    {
        if (Read(PathOf(sessionId)) is not { } entry)
        {
            return false;
        }

        Action<string>? once = log is null ? null : line =>
        {
            if (Logged.TryAdd(line, true)) log(line);
        };
        bool deleted = true;
        foreach (string configFolder in entry.ConfigFolders.Where(Path.IsPathFullyQualified))
        {
            deleted &= ClaudeSessionCleanup.Delete(configFolder, sessionId, once, pause, attempts);
        }

        if (deleted)
        {
            Remove(sessionId);
        }
        else
        {
            Write(sessionId, entry with { Owners = [] });
        }

        return true;
    }

    public void Remove(string sessionId)
    {
        try
        {
            File.Delete(PathOf(sessionId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It stays; a later sweep finds nothing left to delete and removes it.
        }
    }

    /// <summary>
    /// Deletes the recorded sessions that no live process uses, no checkpoint can resume and nobody wrote to in the last
    /// hour. Tries each once. Never throws.
    /// </summary>
    public void Sweep(Action<string>? log = null, Action<int>? pause = null)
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

        DateTime quietSince = (TimeProvider.System.GetUtcNow() - Quiet).UtcDateTime;
        foreach (string file in files)
        {
            string id = Path.GetFileNameWithoutExtension(file);
            try
            {
                if (Guid.TryParse(id, out _)
                    && Read(file) is { } entry
                    && !entry.Owners.Any(IsAlive)
                    && (entry.CheckpointFolder is null || !CheckpointHolds(entry.CheckpointFolder, id))
                    && !entry.ConfigFolders.Any(c => Path.IsPathFullyQualified(c) && ClaudeSessionCleanup.WrittenAfter(c, id, quietSince)))
                {
                    Delete(id, log, pause, attempts: 1);
                }
            }
            catch (Exception ex)
            {
                // One record must not stop a run; it stays for a person to look at.
                string line = $"Autopilot skipped the session record {file} ({ex.GetType().Name}).";
                if (Logged.TryAdd(line, true)) log?.Invoke(line);
            }
        }
    }

    /// <summary>
    /// True when the checkpoint of <paramref name="runFolder"/> can still resume the session; also when that cannot be told:
    /// the checkpoint cannot be read, or the run folder is not there (it was moved).
    /// </summary>
    public static bool CheckpointHolds(string runFolder, string sessionId)
    {
        if (!Directory.Exists(runFolder))
        {
            return true;
        }

        if (!File.Exists(Path.Combine(runFolder, RunCheckpoint.FileName)))
        {
            return false;
        }

        var checkpoint = RunCheckpoint.LoadAsync(runFolder).GetAwaiter().GetResult();
        return checkpoint is null || string.Equals(checkpoint.Session?.Id, sessionId, StringComparison.Ordinal);
    }

    private static (int, string?) Current() => (Environment.ProcessId, IdentityOf(Environment.ProcessId));

    // The boot id and the start time in clock ticks since that boot, as the kernel stores them. .NET's StartTime is
    // worked out from the wall clock on Linux, so it moves when the clock is set. Null elsewhere and when unreadable.
    private static string? IdentityOf(int pid)
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        try
        {
            string stat = File.ReadAllText($"/proc/{pid.ToString(System.Globalization.CultureInfo.InvariantCulture)}/stat");
            // The fields after the program name, which can hold spaces; the start time is field 22, the first one here is 3.
            string[] fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return fields.Length > 19 ? File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim() + "/" + fields[19] : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // In doubt a process is the owner: a session deleted late is better than one deleted while it is used.
    private static bool IsAlive(Owner owner)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(owner.Pid);
            if (process.HasExited)
            {
                return false;
            }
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

        return owner.Identity is null || IdentityOf(owner.Pid) is not { } now || now == owner.Identity;
    }

    private string PathOf(string sessionId) => Path.Combine(Folder, sessionId + ".json");

    private static Entry? Read(string file)
    {
        try
        {
            var entry = File.Exists(file) ? JsonSerializer.Deserialize<Entry>(File.ReadAllText(file)) : null;
            return entry is { ConfigFolders: not null, Owners: not null }
                && entry.ConfigFolders.All(c => !string.IsNullOrEmpty(c)) && entry.Owners.All(o => o is not null) ? entry : null;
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
