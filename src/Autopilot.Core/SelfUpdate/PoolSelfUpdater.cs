using System.Globalization;
using System.Text.Json;
using Autopilot.Core.Updates;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.SelfUpdate;

/// <summary>What the CI of a commit says. <see cref="Unknown"/> (no <c>gh</c>, no run yet) falls back to a local build and test.</summary>
public enum CiState
{
    Green,
    NotGreen,
    Unknown,
}

/// <summary>Where a self-update is. The first three are "in flight": a second update must not start.</summary>
public enum SelfUpdatePhase
{
    Idle,
    Building,
    Stopping,
    Starting,
    Done,
    RolledBack,

    /// <summary>The switch failed and cannot be undone (a migration ran) or the old build did not start again. A person looks.</summary>
    Blocked,
    Failed,
}

/// <summary>The persisted state of the one self-update. It is a file in the workspace, not a database row: after a migration an older build cannot open the database.</summary>
public sealed record SelfUpdateState(
    SelfUpdatePhase Phase,
    string? FromSha,
    string? ToSha,
    string? Folder,
    bool Migrated,
    DateTimeOffset StartedAt,
    string? LastFailedSha = null);

/// <summary>The pools the update stopped: the commands that start them again and whether a person had paused them before.</summary>
public sealed record PoolStop(IReadOnlyList<PoolRunCommand> Commands, IReadOnlyList<string> PausedByUpdate);

/// <summary>A process the update started: its pid and what it is.</summary>
public sealed record StartedProcess(int Pid, string What);

/// <summary>
/// Everything the self-update needs from outside: git and CI, the build, the pool and UI processes, the OS schedules.
/// The real one is <see cref="SelfUpdateHost"/>; tests use a fake, so nothing real is built, stopped or started.
/// </summary>
public interface ISelfUpdateHost
{
    /// <summary>The full sha of <c>origin/main</c> after a fetch; null when it cannot be read.</summary>
    Task<string?> FetchRemoteHeadAsync(CancellationToken ct);

    Task<CiState> CiStateAsync(string sha, CancellationToken ct);

    /// <summary>The fallback when CI is unknown: a local build and the test command, true when both pass.</summary>
    Task<bool> VerifyLocallyAsync(string sha, Action<string> log, CancellationToken ct);

    /// <summary>The highest database migration number in that commit.</summary>
    Task<int> MigrationVersionAsync(string sha, CancellationToken ct);

    /// <summary>The highest migration number of the running build (the version of the database).</summary>
    int CurrentMigrationVersion { get; }

    /// <summary>Publishes the commit into <paramref name="folder"/>, which does not exist yet. True when the exe is there.</summary>
    Task<bool> PublishAsync(string sha, string folder, Action<string> log, CancellationToken ct);

    /// <summary>Pauses the pools, waits for the tasks to finish (the saved-work stop after a timeout) and returns when no pool process runs. Null when it could not stop.</summary>
    Task<PoolStop?> StopPoolsAsync(Action<string> log, CancellationToken ct);

    /// <summary>Lifts the pause the update made, so the pools run (when they were started) or wait for a start.</summary>
    void ResumePools(PoolStop stop, Action<string> log);

    /// <summary>Stops the running UI. True when one ran.</summary>
    Task<bool> StopUiAsync(Action<string> log, CancellationToken ct);

    /// <summary>Starts the pool run and the UI of a build, outside this process (the same way the start scripts do).</summary>
    StartedProcess StartPool(string exe, PoolRunCommand command, Action<string> log);

    StartedProcess StartUi(string exe, Action<string> log);

    /// <summary>Stops processes the update started (and their children).</summary>
    void Stop(IEnumerable<StartedProcess> processes, Action<string> log);

    /// <summary>True when the started pool beats (or, after a migration, still lives) and the UI answers.</summary>
    Task<bool> IsHealthyAsync(IReadOnlyList<StartedProcess> started, bool uiExpected, DateTimeOffset since, CancellationToken ct);

    /// <summary>Installs the OS job of every enabled prompt schedule again so it runs <paramref name="exe"/>. Returns how many.</summary>
    Task<int> RepointSchedulesAsync(string exe, Action<string> log, CancellationToken ct);

    /// <summary>Writes one pool event for the switch. Best effort: a database a newer build moved on may refuse it.</summary>
    void RecordEvent(string text);
}

public enum SelfUpdateResult
{
    Off,
    UpToDate,
    InFlight,
    NeedsPerson,
    NotGreen,
    BuildFailed,
    CouldNotStop,
    Switched,
    RolledBack,
    MigrationBlocked,
    Failed,
}

public sealed record SelfUpdateOutcome(SelfUpdateResult Result, string Message)
{
    public bool Changed => Result is SelfUpdateResult.Switched or SelfUpdateResult.RolledBack or SelfUpdateResult.MigrationBlocked or SelfUpdateResult.Failed;
}

public sealed class SelfUpdateOptions
{
    /// <summary>The folder of the build that runs now, for example <c>...\app-7c5798e</c>. New builds go next to it.</summary>
    public required string CurrentFolder { get; init; }

    /// <summary>The short sha of the running build (clone source), or its version number (feed source).</summary>
    public required string CurrentSha { get; init; }

    /// <summary>Where the new build comes from: a commit of main, or a release on the package feed (the default rule of <c>autopilot update</c>).</summary>
    public UpdateSource Source { get; init; } = UpdateSource.Clone;

    public string ExeName { get; init; } = OperatingSystem.IsWindows() ? "autopilot.exe" : "autopilot";

    /// <summary>How long the new pool and UI get to report healthy before the old build starts again.</summary>
    public TimeSpan HealthTimeout { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>A phase that is older than this is not "in flight": the process that set it is gone.</summary>
    public TimeSpan InFlightLimit { get; init; } = TimeSpan.FromHours(6);

    public Func<DateTimeOffset> Now { get; init; } = () => TimeProvider.System.GetUtcNow();

    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = (span, ct) => Task.Delay(span, ct);
}

/// <summary>The switch: <c>pool.selfUpdate</c> (off by default) and the files the update keeps in the workspace.</summary>
public sealed class SelfUpdateStore(string workspaceRoot, WorkspaceSettings? settings)
{
    public const string SettingName = "pool.selfUpdate";

    public string Folder => Path.Combine(workspaceRoot, "self-update");

    public string WorkspaceRoot => workspaceRoot;

    public string LogPath => Path.Combine(Folder, "self-update.log");

    private string StatePath => Path.Combine(Folder, "state.json");

    private string AlertPath => Path.Combine(Folder, "alert.txt");

    public bool Enabled => settings?.GetBool(SettingName) == true;

    public void SetEnabled(bool on) => settings?.Set(SettingName, on ? "true" : "false");

    public SelfUpdateState? Read()
    {
        try
        {
            return JsonSerializer.Deserialize<SelfUpdateState>(File.ReadAllText(StatePath));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Write(SelfUpdateState state)
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(StatePath, JsonSerializer.Serialize(state));
    }

    /// <summary>The one Inbox message for a person (a blocked or rolled-back update), or null.</summary>
    public string? Alert => File.Exists(AlertPath) ? File.ReadAllText(AlertPath).Trim() is { Length: > 0 } text ? text : null : null;

    public DateTimeOffset? AlertAt => File.Exists(AlertPath) ? new DateTimeOffset(File.GetLastWriteTimeUtc(AlertPath), TimeSpan.Zero) : null;

    public void SetAlert(string text)
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(AlertPath, text);
    }

    /// <summary>A person has read it; the update may run again.</summary>
    public void ClearAlert()
    {
        if (File.Exists(AlertPath))
        {
            File.Delete(AlertPath);
        }

        if (Read() is { Phase: SelfUpdatePhase.Blocked or SelfUpdatePhase.Failed or SelfUpdatePhase.Starting or SelfUpdatePhase.Stopping or SelfUpdatePhase.Building } state)
        {
            Write(state with { Phase = SelfUpdatePhase.Idle });
        }
    }

    public void Log(string line)
    {
        Directory.CreateDirectory(Folder);
        File.AppendAllText(LogPath, TimeProvider.System.GetUtcNow().ToString("u", CultureInfo.InvariantCulture) + " " + line + Environment.NewLine);
    }
}

/// <summary>
/// Moves the pool to a newer build of <c>main</c> without a person (ADR 0067). Off unless <c>pool.selfUpdate</c> is on.
/// Steps: detect (a newer commit, CI green), build into its own folder <c>app-&lt;sha&gt;</c>, stop the pools between tasks,
/// start pool and UI from the new folder, check they are healthy, point the schedules at the new exe. When the new build
/// is not healthy the old one starts again; when the new build ran a database migration it cannot, so the update stops
/// and leaves one Inbox item. Old and new build never run at the same time, and only one update is in flight.
/// </summary>
public sealed class PoolSelfUpdater(ISelfUpdateHost host, SelfUpdateStore store, SelfUpdateOptions options)
{
    public async Task<SelfUpdateOutcome> RunAsync(bool dryRun, CancellationToken ct)
    {
        if (!store.Enabled)
        {
            return new SelfUpdateOutcome(SelfUpdateResult.Off, "Self-update is off (pool.selfUpdate).");
        }

        var state = store.Read();
        if (store.Alert is { } alert)
        {
            return new SelfUpdateOutcome(SelfUpdateResult.NeedsPerson, "A person has to look first: " + alert);
        }

        if (state is { Phase: SelfUpdatePhase.Building or SelfUpdatePhase.Stopping or SelfUpdatePhase.Starting } && options.Now() - state.StartedAt < options.InFlightLimit)
        {
            return new SelfUpdateOutcome(SelfUpdateResult.InFlight, $"A self-update to {state.ToSha} is already in flight ({state.Phase}).");
        }

        var head = await host.FetchRemoteHeadAsync(ct).ConfigureAwait(false);
        if (head is null)
        {
            return new SelfUpdateOutcome(SelfUpdateResult.UpToDate, "Could not read origin/main; nothing to do.");
        }

        var feed = options.Source == UpdateSource.Feed;
        var target = feed ? head : head[..Math.Min(7, head.Length)];
        if (feed
            ? !PackageFeed.IsNewer(head, AppVersion.Parse(options.CurrentSha))
            : head.StartsWith(options.CurrentSha, StringComparison.OrdinalIgnoreCase) || target.Equals(options.CurrentSha, StringComparison.OrdinalIgnoreCase))
        {
            return new SelfUpdateOutcome(SelfUpdateResult.UpToDate, $"The pool already runs {options.CurrentSha}.");
        }

        if (string.Equals(state?.LastFailedSha, target, StringComparison.OrdinalIgnoreCase))
        {
            return new SelfUpdateOutcome(SelfUpdateResult.UpToDate, $"{target} failed before; waiting for a newer commit.");
        }

        if (!await IsGreenAsync(head, ct).ConfigureAwait(false))
        {
            return new SelfUpdateOutcome(SelfUpdateResult.NotGreen, $"origin/main {target} is not green; no update.");
        }

        if (dryRun)
        {
            return new SelfUpdateOutcome(SelfUpdateResult.Switched, $"Would update {options.CurrentSha} to {target} (dry run).");
        }

        return await UpdateAsync(head, target, ct).ConfigureAwait(false);
    }

    private async Task<bool> IsGreenAsync(string head, CancellationToken ct)
    {
        switch (await host.CiStateAsync(head, ct).ConfigureAwait(false))
        {
            case CiState.Green:
                return true;
            case CiState.NotGreen:
                return false;
            default:
                store.Log("CI state unknown; building and testing locally.");
                return await host.VerifyLocallyAsync(head, store.Log, ct).ConfigureAwait(false);
        }
    }

    private async Task<SelfUpdateOutcome> UpdateAsync(string head, string target, CancellationToken ct)
    {
        var previousExe = Path.Combine(options.CurrentFolder, options.ExeName);
        var folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(options.CurrentFolder.TrimEnd('\\', '/')))!, "app-" + target);
        var migrated = await host.MigrationVersionAsync(head, ct).ConfigureAwait(false) > host.CurrentMigrationVersion;
        var state = new SelfUpdateState(SelfUpdatePhase.Building, options.CurrentSha, target, folder, migrated, options.Now(), store.Read()?.LastFailedSha);
        store.Write(state);
        store.Log($"Self-update {options.CurrentSha} -> {target}{(migrated ? options.Source == UpdateSource.Feed ? " (a release's migrations are not known in advance: no way back)" : " (has a database migration: no way back)" : string.Empty)}.");

        // 1. Build into its own folder. The running build's folder is never touched.
        if (!await EnsureBuiltAsync(head, folder, ct).ConfigureAwait(false))
        {
            store.Write(state with { Phase = SelfUpdatePhase.Failed, LastFailedSha = target });
            return new SelfUpdateOutcome(SelfUpdateResult.BuildFailed, $"The build of {target} failed; the pool keeps running {options.CurrentSha}.");
        }

        // 2. Stop between tasks. From here on the pool does not take new tasks.
        store.Write(state with { Phase = SelfUpdatePhase.Stopping });
        host.RecordEvent($"Self-update to {target} started: the pool stops between tasks.");
        var stop = await host.StopPoolsAsync(store.Log, ct).ConfigureAwait(false);
        if (stop is null)
        {
            store.Write(state with { Phase = SelfUpdatePhase.Idle });
            store.Log("The pools did not stop (cancelled); the update did not run.");
            return new SelfUpdateOutcome(SelfUpdateResult.CouldNotStop, "The pools did not stop in time; the update did not run.");
        }

        // 3. Start the new build. Nothing of the old build runs now except this process.
        store.Write(state with { Phase = SelfUpdatePhase.Starting });
        var uiWas = await host.StopUiAsync(store.Log, ct).ConfigureAwait(false);
        var newExe = Path.Combine(folder, options.ExeName);
        var started = StartAll(newExe, stop, uiWas);
        if (await WaitHealthyAsync(started, uiWas, ct).ConfigureAwait(false))
        {
            var count = await host.RepointSchedulesAsync(newExe, store.Log, ct).ConfigureAwait(false);
            host.ResumePools(stop, store.Log);
            store.Write(state with { Phase = SelfUpdatePhase.Done });
            store.Log($"Switched to {target}; {count} schedule(s) point at it.");
            host.RecordEvent($"Self-update: the pool now runs {target} (was {options.CurrentSha}); {count} schedule(s) re-pointed.");
            return new SelfUpdateOutcome(SelfUpdateResult.Switched, $"The pool now runs {target}.");
        }

        // 4. The new build is not healthy.
        store.Log($"The new build {target} was not healthy in {options.HealthTimeout.TotalMinutes:0} minutes.");
        host.Stop(started, store.Log);
        if (migrated)
        {
            var text = $"Self-update to {target} failed after a database migration ran, so the old build {options.CurrentSha} cannot start again (it would not open the database). "
                + $"The pool is stopped and paused. Look at {store.LogPath}, fix or start a newer build by hand, then run 'autopilot pool self-update --clear'.";
            var dbPath = Path.Combine(store.WorkspaceRoot, Workspace.Workspace.DatabaseFileName);
            var backup = Workspace.Workspace.Backups(dbPath).FirstOrDefault(b => b.From == host.CurrentMigrationVersion);
            if (backup.Path is not null)
            {
                text += $" To start the old build again, stop Autopilot and copy {backup.Path} over {dbPath} (data written since the migration is lost); nothing is restored automatically.";
            }

            store.SetAlert(text);
            store.Write(state with { Phase = SelfUpdatePhase.Blocked, LastFailedSha = target });
            return new SelfUpdateOutcome(SelfUpdateResult.MigrationBlocked, text);
        }

        var back = StartAll(previousExe, stop, uiWas);
        if (await WaitHealthyAsync(back, uiWas, ct).ConfigureAwait(false))
        {
            host.ResumePools(stop, store.Log);
            var text = $"Self-update to {target} was rolled back: the new build was not healthy. The pool runs {options.CurrentSha} again. Look at {store.LogPath}; the update waits for a newer commit.";
            store.SetAlert(text);
            store.Write(state with { Phase = SelfUpdatePhase.RolledBack, LastFailedSha = target });
            host.RecordEvent($"Self-update to {target} rolled back to {options.CurrentSha}.");
            return new SelfUpdateOutcome(SelfUpdateResult.RolledBack, text);
        }

        host.Stop(back, store.Log);
        var failed = $"Self-update to {target} failed and the old build {options.CurrentSha} did not start again either. The pool is stopped and paused. Start it by hand, then run 'autopilot pool self-update --clear'. Log: {store.LogPath}.";
        store.SetAlert(failed);
        store.Write(state with { Phase = SelfUpdatePhase.Failed, LastFailedSha = target });
        return new SelfUpdateOutcome(SelfUpdateResult.Failed, failed);
    }

    private async Task<bool> EnsureBuiltAsync(string head, string folder, CancellationToken ct)
    {
        if (string.Equals(Path.GetFullPath(folder), Path.GetFullPath(options.CurrentFolder), StringComparison.OrdinalIgnoreCase))
        {
            return false; // never publish over the running build
        }

        var exe = Path.Combine(folder, options.ExeName);
        if (File.Exists(exe) && File.Exists(Path.Combine(folder, ".self-update-ok")))
        {
            store.Log($"{folder} is already built.");
            return true;
        }

        if (Directory.Exists(folder))
        {
            store.Log($"{folder} exists but is not a finished build of this update; not touching it.");
            return false;
        }

        if (!await host.PublishAsync(head, folder, store.Log, ct).ConfigureAwait(false) || !File.Exists(exe))
        {
            return false;
        }

        File.WriteAllText(Path.Combine(folder, ".self-update-ok"), head);
        return true;
    }

    private List<StartedProcess> StartAll(string exe, PoolStop stop, bool ui)
    {
        var started = new List<StartedProcess>();
        foreach (var command in stop.Commands)
        {
            started.Add(host.StartPool(exe, command, store.Log));
        }

        if (ui)
        {
            started.Add(host.StartUi(exe, store.Log));
        }

        return started;
    }

    private async Task<bool> WaitHealthyAsync(IReadOnlyList<StartedProcess> started, bool ui, CancellationToken ct)
    {
        var since = options.Now();
        var deadline = since + options.HealthTimeout;
        while (true)
        {
            if (await host.IsHealthyAsync(started, ui, since, ct).ConfigureAwait(false))
            {
                return true;
            }

            if (options.Now() >= deadline)
            {
                return false;
            }

            await options.Delay(options.Poll, ct).ConfigureAwait(false);
        }
    }
}
