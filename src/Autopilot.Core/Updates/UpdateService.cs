using System.Reflection;
using System.Text;
using Autopilot.Core.Jobs;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Updates;

/// <summary>How this copy of Autopilot was installed. Only a global .NET tool can be updated by the tool itself.</summary>
public enum InstallKind
{
    GlobalTool,
    Other,
}

public enum UpdateState
{
    /// <summary>The new version is installed. A restart loads it.</summary>
    Updated,

    /// <summary>The update continues after this program exits (Windows). The log says how it ended.</summary>
    Scheduled,

    /// <summary>Downloaded and checked, but this install cannot be updated from here. <see cref="UpdateResult.Command"/> is the command to run.</summary>
    Manual,

    /// <summary>Nothing was changed: work is running, the checksum did not match, or there is nothing newer.</summary>
    Refused,

    /// <summary>The update failed and the previous version is in place again.</summary>
    RolledBack,

    /// <summary>The update failed and the previous version could not be confirmed. The message says what to run.</summary>
    Failed,
}

public sealed record UpdateResult(UpdateState State, string Message, string? Command = null);

/// <summary>What the page and <c>autopilot update --check</c> show.</summary>
public sealed record UpdateStatus(AppVersion Current, bool CheckEnabled, DateTimeOffset? CheckedAt, UpdateInfo? Latest, InstallKind Install, UpdateOutcome? Outcome, string? ClonePath, string? CloneSource, UpdateSource Source = UpdateSource.Clone);

/// <summary>The program that starts Autopilot's UI again after an update, and a UI process that must be stopped first (Windows locks its files).</summary>
/// <param name="AlsoStart">Programs the helper starts after the update, such as pool runs that were stopped for it (Windows).</param>
public sealed record UpdateRestart(string File, IReadOnlyList<string> Arguments, int? StopPid = null, IReadOnlyList<PoolRunCommand>? AlsoStart = null);

/// <summary>A snapshot of the update log: the lines so far and how it ended (null while it still runs).</summary>
public sealed record UpdateProgress(IReadOnlyList<string> Lines, string? Result);

/// <summary>
/// Checks for a newer release once a day and installs it on request: download, checksum, <c>dotnet tool update</c>,
/// and a way back when it fails. It never updates by itself.
/// </summary>
public sealed class UpdateService
{
    public const string ResultPrefix = "RESULT ";

    private readonly Workspace.Workspace _workspace;
    private readonly UpdateOptions _options;
    private readonly UpdateSettings _settings;
    private readonly CommitFeed _feed;
    private readonly HttpClient _http;

    private readonly UpdateSource? _explicitSource;

    /// <param name="source">Where the new version comes from. Null chooses it by <see cref="ChooseSource"/>: the package feed unless this is a clone build or a clone was chosen.</param>
    public UpdateService(Workspace.Workspace workspace, UpdateOptions? options = null, UpdateSource? source = null)
    {
        _workspace = workspace;
        _options = options ?? new UpdateOptions();
        _explicitSource = source;
        _settings = new UpdateSettings(new WorkspaceSettings(workspace));
        _http = _options.Http ?? new HttpClient();
        _feed = new CommitFeed(_http, _options.Feed);
    }

    public UpdateSettings Settings => _settings;

    /// <summary>Where releases are looked up (the real NuGet.org feed unless a test points it elsewhere).</summary>
    public PackageFeedOptions PackageOptions => _options.Packages;

    /// <summary>Where this service looks for and installs the new version: what the caller asked for, else the rule of <see cref="ChooseSource"/>.</summary>
    public UpdateSource Source => _explicitSource ?? ChooseSource(Current, _options.Source, _settings.Clone, fromClone: false);

    /// <summary>
    /// The one rule of every update path (<c>autopilot update</c>, the UI banner and button, <c>pool self-update</c>): the newest
    /// release on NuGet.org, unless the clone is asked for (<c>--from-clone</c>, <c>--clone</c>), a clone was chosen and
    /// remembered in the workspace, or the running build is itself a clone build (its version has a <c>-main.</c> pre-release part).
    /// </summary>
    public static UpdateSource ChooseSource(AppVersion current, UpdateSource configured, string? rememberedClone, bool fromClone) =>
        fromClone || configured == UpdateSource.Clone || rememberedClone is { Length: > 0 } || IsCloneBuild(current)
            ? UpdateSource.Clone
            : UpdateSource.Feed;

    /// <summary>True for a build packed from a clone by an update (<c>1.0.0-main.1942</c>).</summary>
    public static bool IsCloneBuild(AppVersion current) => current.Number.Contains("-main.", StringComparison.Ordinal);

    /// <summary>The page of a release, which says what is new in it.</summary>
    public static string ReleaseNotesUrl(string release) => $"https://github.com/{CommitFeedOptions.Repository}/releases/tag/v{release}";

    /// <summary>The release on the feed as a finding, so the banner and the update treat both sources alike.</summary>
    public UpdateInfo ReleaseInfo(string release) => new(release, null, [], ReleaseNotesUrl(release)) { From = Current.Number, IsRelease = true };

    private async Task<UpdateCheck> CheckAsync(CancellationToken ct)
    {
        if (Source != UpdateSource.Feed)
        {
            return await _feed.CheckAsync(Current, ct).ConfigureAwait(false);
        }

        return await LatestReleaseAsync(ct).ConfigureAwait(false) is not { } release
            ? new UpdateCheck(UpdateOutcome.Unknown, null)
            : PackageFeed.IsNewer(release, Current)
                ? new UpdateCheck(UpdateOutcome.Available, ReleaseInfo(release))
                : new UpdateCheck(UpdateOutcome.UpToDate, null);
    }

    /// <summary>The newest stable release on the package feed, or null when the feed cannot be reached.</summary>
    public Task<string?> LatestReleaseAsync(CancellationToken ct) => new PackageFeed(_http, _options.Packages).LatestAsync(ct);

    public AppVersion Current => _options.Current ?? AppVersion.Current();

    public string UpdatesFolder => _options.UpdatesFolder ?? Path.Combine(_workspace.Root, "updates");

    public string LogPath => Path.Combine(UpdatesFolder, "update.log");

    public bool RunsInPlace => _options.RunsInPlace ?? !OperatingSystem.IsWindows();

    public InstallKind Install()
    {
        var path = _options.ProcessPath ?? Environment.ProcessPath;
        if (string.IsNullOrEmpty(path))
        {
            return InstallKind.Other;
        }

        var tools = Path.GetFullPath(_options.ToolsFolderOrDefault()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(tools, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            ? InstallKind.GlobalTool
            : InstallKind.Other;
    }

    // ---------- the check ----------

    /// <summary>
    /// The state of the update. Asks the feed only when <paramref name="force"/> is set or the daily check is due and switched
    /// on; otherwise it answers from what the last check stored, and sends nothing.
    /// </summary>
    public async Task<UpdateStatus> StatusAsync(bool force, CancellationToken ct)
    {
        UpdateOutcome? outcome = null;
        var now = _options.Now();
        if (_settings.Cached() is { } old && !IsForThisBuild(old))
        {
            // Another build made this finding (an update or a rebuild since): ask again instead of showing it.
            _settings.Forget();
        }

        if (force || _settings.Due(now))
        {
            var check = await CheckAsync(ct).ConfigureAwait(false);
            _settings.Record(check, now);
            outcome = check.Outcome;
            if (_settings.DatabaseTooNew)
            {
                // The finding could not be stored; answer from the check itself.
                var (path, source) = ResolveClone();
                return new UpdateStatus(Current, _settings.Enabled, now, check.Outcome == UpdateOutcome.Available ? check.Latest : null, Install(), outcome, path, source, Source);
            }
        }

        return Snapshot(outcome);
    }

    /// <summary>The state from what is stored. Never touches the network.</summary>
    public UpdateStatus Snapshot(UpdateOutcome? outcome = null)
    {
        var cached = _settings.Cached();
        var stillNewer = cached is not null && IsForThisBuild(cached);
        var (clone, source) = ResolveClone();
        return new UpdateStatus(Current, _settings.Enabled, _settings.CheckedAt, stillNewer ? cached : null, Install(), outcome, clone, source, Source);
    }

    private bool IsForThisBuild(UpdateInfo info) => Source == UpdateSource.Feed
        ? info.IsRelease && string.Equals(info.From, Current.Number, StringComparison.Ordinal) && PackageFeed.IsNewer(info.Head, Current)
        : !info.IsRelease && Current.Commit is { } commit && string.Equals(info.From, commit, StringComparison.OrdinalIgnoreCase);

    // ---------- the update ----------

    /// <summary>The clone this build came from, or the one chosen in Settings (which wins). Null when neither is known.</summary>
    public (string? Path, string? Source) ResolveClone()
    {
        if (_settings.Clone is { } chosen)
        {
            return (chosen, "chosen");
        }

        var built = _options.BuiltFrom ?? typeof(UpdateService).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "AutopilotSourceRoot")?.Value;
        return string.IsNullOrWhiteSpace(built) ? (null, null) : (built, "built");
    }

    /// <summary>The commands a person runs by hand to update from a clone.</summary>
    public static string ManualCommands(string? clone) => string.Join(Environment.NewLine,
        $"cd {Quote(clone ?? "<your clone of the repository>")}",
        "git pull --ff-only origin main",
        "dotnet pack src/Autopilot.Cli -c Release -o artifacts",
        "dotnet tool update --global Autopilot --add-source artifacts");

    /// <summary>The command that installs the newest release from the package feed.</summary>
    public const string FeedCommand = "dotnet tool update --global Autopilot --add-source " + PackageFeedOptions.SourceUrl;

    /// <summary>The command that installs a packed version from a folder (or, with no folder, the newest release from the feed).</summary>
    public static string CommandFor(string version, string? folder) => folder is null
        ? FeedCommand
        : $"dotnet tool update --global Autopilot --version {version} --add-source {Quote(folder)} --allow-downgrade";

    private static string Label(string version, string? folder) => folder is null ? "The newest release of Autopilot" : $"Autopilot {version}";

    /// <summary>The first lines of an update: where it comes from and which version it installs (and why the clone is used when it was remembered).</summary>
    public IReadOnlyList<string> DescribeSource(UpdateInfo info)
    {
        if (Source == UpdateSource.Feed)
        {
            return [$"Updating from NuGet.org: Autopilot {Current.Number} to release {info.Head}."];
        }

        var (clone, _) = ResolveClone();
        var lines = new List<string> { $"Updating from the clone {clone ?? "(unknown)"}: Autopilot {Current.Number} to main at {info.HeadShort}." };
        if (_explicitSource is null && _settings.Clone is { } chosen)
        {
            lines.Add($"clone chosen in Settings: {chosen}");
        }

        return lines;
    }

    private static UpdateResult? CloneMissing(string? clone) =>
        clone is null || !Directory.Exists(clone) || !(Directory.Exists(Path.Combine(clone, ".git")) || File.Exists(Path.Combine(clone, ".git")))
            ? new UpdateResult(UpdateState.Manual, clone is null
                ? "Autopilot does not know the clone it was built from. Choose it in Settings (Autopilot version), or run:"
                : $"The folder {clone} is not a git checkout any more. Choose the clone in Settings (Autopilot version), or run:", ManualCommands(clone))
            : null;

    /// <summary>
    /// The checks of a clone that can refuse: no changed tracked file (an untracked file is no reason), on main, and no untracked
    /// file that the incoming commits add (where git can tell after a fetch). Null when the clone is fine.
    /// </summary>
    private static async Task<UpdateResult?> CloneChecksAsync(string clone, Func<string, IReadOnlyList<string>, string, Task<RunOutcome>> run)
    {
        var status = await run("git", ["status", "--porcelain", "--untracked-files=no"], clone).ConfigureAwait(false);
        if (status.ExitCode != 0)
        {
            return new UpdateResult(UpdateState.Manual, "git could not read the clone. Run:", ManualCommands(clone));
        }

        if (status.Output.Trim().Length > 0)
        {
            return new UpdateResult(UpdateState.Refused, $"The clone {clone} has local changes, so nothing was pulled. Commit or stash them, then update. Or run the commands yourself:", ManualCommands(clone));
        }

        var branch = await run("git", ["rev-parse", "--abbrev-ref", "HEAD"], clone).ConfigureAwait(false);
        if (branch.ExitCode != 0 || branch.Output.Trim() != "main")
        {
            return new UpdateResult(UpdateState.Manual, $"The clone is on branch \"{branch.Output.Trim()}\", not main, so nothing was pulled. Switch it to main, or run:", ManualCommands(clone));
        }

        // Where git can tell: an untracked file that an incoming commit adds would make the pull fail.
        if ((await run("git", ["fetch", "origin", "main"], clone).ConfigureAwait(false)).ExitCode != 0)
        {
            return null;
        }

        var untracked = await run("git", ["ls-files", "--others", "--exclude-standard"], clone).ConfigureAwait(false);
        if (untracked.ExitCode != 0 || untracked.Output.Trim().Length == 0)
        {
            return null;
        }

        var incoming = await run("git", ["diff", "--name-only", "--diff-filter=A", "HEAD", "origin/main"], clone).ConfigureAwait(false);
        if (incoming.ExitCode != 0)
        {
            return null;
        }

        static HashSet<string> Lines(string text) => [.. text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        var clash = Lines(untracked.Output).Intersect(Lines(incoming.Output), StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return clash.Count == 0
            ? null
            : new UpdateResult(UpdateState.Refused, $"The clone {clone} has untracked files that the update would overwrite: {string.Join(", ", clash)}. Move or remove them, then update. Nothing was pulled.", ManualCommands(clone));
    }

    /// <summary>
    /// Every check that can refuse an update, made before anything is paused: the install is a global tool; for the feed, the
    /// version list can be read and has a newer release; for a clone, the folder, the branch, the tracked files, untracked files
    /// an incoming change would overwrite, and something newer on main. Null when the update can go ahead. <see cref="ApplyAsync(UpdateInfo, Action{string}?, UpdateRestart?, bool, CancellationToken)"/> checks again.
    /// </summary>
    public async Task<UpdateResult?> PreflightAsync(Action<string>? log, CancellationToken ct)
    {
        var source = Source;
        if (source == UpdateSource.Clone && Current.Commit is null)
        {
            return new UpdateResult(UpdateState.Refused, "This build does not know which commit it came from, so it cannot tell what to update.");
        }

        var (clone, _) = ResolveClone();
        if (Install() != InstallKind.GlobalTool)
        {
            return new UpdateResult(UpdateState.Manual, "This copy of Autopilot was not installed as a global .NET tool, so it cannot update itself. Run:", source == UpdateSource.Feed ? FeedCommand : ManualCommands(clone));
        }

        if (source == UpdateSource.Feed)
        {
            if (await LatestReleaseAsync(ct).ConfigureAwait(false) is not { } release)
            {
                return new UpdateResult(UpdateState.Refused, "Could not read the version list from NuGet.org, so nothing was changed. Try again later.");
            }

            return PackageFeed.IsNewer(release, Current)
                ? null
                : new UpdateResult(UpdateState.Refused, $"There is nothing newer to install: this is the latest release ({release}).");
        }

        if (CloneMissing(clone) is { } missing)
        {
            return missing;
        }

        async Task<RunOutcome> Run(string file, IReadOnlyList<string> args, string cwd)
        {
            log?.Invoke("> " + file + " " + string.Join(' ', args));
            return await _options.Runner.RunAsync(file, args, cwd, ct).ConfigureAwait(false);
        }

        if (await CloneChecksAsync(clone!, Run).ConfigureAwait(false) is { } refusal)
        {
            return refusal;
        }

        return (await _feed.CheckAsync(Current, ct).ConfigureAwait(false)).Outcome == UpdateOutcome.UpToDate
            ? new UpdateResult(UpdateState.Refused, "There is nothing newer to install: this is the latest commit of main.")
            : null;
    }

    /// <summary>
    /// Does by program what a person does by hand: <c>git pull</c> of main in the clone, <c>dotnet pack</c>, then
    /// <c>dotnet tool update</c>. Refuses while work runs or when the clone has local changes; shows the commands where it cannot run.
    /// </summary>
    /// <param name="restart">The program that starts the UI again after a deferred update; null when no UI runs.</param>
    public Task<UpdateResult> ApplyAsync(UpdateInfo info, Action<string>? progress, UpdateRestart? restart, CancellationToken ct) =>
        ApplyAsync(info, progress, restart, ignoreRunningWork: false, ct);

    /// <param name="ignoreRunningWork">True when a person saw that work runs and chose to continue anyway.</param>
    public async Task<UpdateResult> ApplyAsync(UpdateInfo info, Action<string>? progress, UpdateRestart? restart, bool ignoreRunningWork, CancellationToken ct)
    {
        Directory.CreateDirectory(UpdatesFolder);
        File.WriteAllText(LogPath, string.Empty);
        void Log(string line)
        {
            File.AppendAllText(LogPath, line + Environment.NewLine);
            progress?.Invoke(line);
        }

        UpdateResult End(UpdateResult result, string tag)
        {
            Log(ResultPrefix + tag + " " + result.Message);
            return result;
        }

        async Task<RunOutcome> Run(string file, IReadOnlyList<string> args, string cwd)
        {
            Log("> " + file + " " + string.Join(' ', args));
            var run = await _options.Runner.RunAsync(file, args, cwd, ct).ConfigureAwait(false);
            LogOutput(run.Output, Log);
            return run;
        }

        try
        {
            var source = Source;
            if (source == UpdateSource.Clone && Current.Commit is null)
            {
                return End(new UpdateResult(UpdateState.Refused, "This build does not know which commit it came from, so it cannot tell what to update."), "refused");
            }

            var running = UpdateGuard.Busy(_workspace, _options.IsProcessAlive, _options.Now());
            if (ignoreRunningWork && running.Count > 0)
            {
                Log("Continuing although work runs, as chosen: " + string.Join("; ", running.Select(b => $"in project {b.Key} {b.Reason}")));
            }
            else if (UpdateGuard.Sentence(running) is { } busy)
            {
                return End(new UpdateResult(UpdateState.Refused, busy), "refused");
            }

            if (source == UpdateSource.Feed)
            {
                return await ApplyFromFeedAsync(restart, Log, Run, ct).ConfigureAwait(false);
            }

            var (clone, _) = ResolveClone();
            if (Install() != InstallKind.GlobalTool)
            {
                return End(new UpdateResult(UpdateState.Manual, "This copy of Autopilot was not installed as a global .NET tool, so it cannot update itself. Run:", ManualCommands(clone)), "manual");
            }

            if (CloneMissing(clone) is { } missing)
            {
                return End(missing, "manual");
            }

            clone ??= string.Empty;

            if (await CloneChecksAsync(clone, Run).ConfigureAwait(false) is { } cloneRefusal)
            {
                return End(cloneRefusal, cloneRefusal.State == UpdateState.Manual ? "manual" : "refused");
            }

            var pull = await Run("git", ["pull", "--ff-only", "origin", "main"], clone).ConfigureAwait(false);
            if (pull.ExitCode != 0)
            {
                return End(new UpdateResult(UpdateState.Failed, "git pull failed, so nothing was installed and the installed version is unchanged."), "failed");
            }

            var version = await TaggedCloneVersionAsync(clone, Run).ConfigureAwait(false);
            if (version is null)
            {
                var count = (await Run("git", ["rev-list", "--count", "HEAD"], clone).ConfigureAwait(false)).Output.Trim();
                version = $"{CloneBaseNumber(clone)}-main.{(count.Length > 0 && count.All(char.IsAsciiDigit) ? count : "0")}";
            }

            var folder = Path.Combine(UpdatesFolder, version);
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }

            var pack = await Run("dotnet", ["pack", Path.Combine("src", "Autopilot.Cli"), "-c", "Release", "-o", folder, $"-p:Version={version}"], clone).ConfigureAwait(false);
            if (pack.ExitCode != 0)
            {
                return End(new UpdateResult(UpdateState.Failed, "dotnet pack failed, so nothing was installed and the installed version is unchanged. The clone itself was updated."), "failed");
            }

            if (await WaitForOthersAsync(restart, Log, ct).ConfigureAwait(false) is { } held)
            {
                return End(held, "refused");
            }

            var command = CommandFor(version, folder);
            var previous = SavePrevious(Current.Number, Log);
            if (!RunsInPlace)
            {
                return Defer(version, folder, previous, restart, command, Log);
            }

            Log("Running: " + command);
            var run = await InstallWithRetryAsync(() => Run("dotnet", UpdateArguments(version, folder), UpdatesFolder), restart, Log, ct).ConfigureAwait(false);
            if (run.ExitCode == 0)
            {
                return End(new UpdateResult(UpdateState.Updated, $"Autopilot {version} is installed. Restart Autopilot to use it."), "updated");
            }

            Log($"The update failed (exit code {run.ExitCode}). Checking that the previous version still works.");
            return End(await RollBackAsync(previous, command, Log, ct).ConfigureAwait(false), "rollback");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return End(new UpdateResult(UpdateState.Failed, $"The update stopped: {ex.Message}"), "failed");
        }
    }

    /// <summary>The update from the package feed: <c>dotnet tool update</c> of the newest release, and a way back when it fails.</summary>
    private async Task<UpdateResult> ApplyFromFeedAsync(UpdateRestart? restart, Action<string> log, Func<string, IReadOnlyList<string>, string, Task<RunOutcome>> run, CancellationToken ct)
    {
        UpdateResult End(UpdateResult result, string tag)
        {
            log(ResultPrefix + tag + " " + result.Message);
            return result;
        }

        if (Install() != InstallKind.GlobalTool)
        {
            return End(new UpdateResult(UpdateState.Manual, "This copy of Autopilot was not installed as a global .NET tool, so it cannot update itself. Run:", FeedCommand), "manual");
        }

        if (await WaitForOthersAsync(restart, log, ct).ConfigureAwait(false) is { } held)
        {
            return End(held, "refused");
        }

        var previous = SavePrevious(Current.Number, log);
        if (!RunsInPlace)
        {
            return Defer("newest", null, previous, restart, FeedCommand, log);
        }

        log("Running: " + FeedCommand);
        var result = await InstallWithRetryAsync(() => run("dotnet", FeedArguments, UpdatesFolder), restart, log, ct).ConfigureAwait(false);
        if (result.ExitCode == 0)
        {
            return End(new UpdateResult(UpdateState.Updated, "The newest release of Autopilot is installed. Restart Autopilot to use it."), "updated");
        }

        log($"The update failed (exit code {result.ExitCode}). Checking that the previous version still works.");
        return End(await RollBackAsync(previous, FeedCommand, log, ct).ConfigureAwait(false), "rollback");
    }

    /// <summary>
    /// Names the other running Autopilot programs of this install (they hold its files, and the install would fail and roll back)
    /// and waits for them to end, for at most <see cref="UpdateOptions.ProcessWait"/>. Never stops one. Null when the way is clear;
    /// a refusal that lists them when they are still there after the wait.
    /// </summary>
    private async Task<UpdateResult?> WaitForOthersAsync(UpdateRestart? restart, Action<string> log, CancellationToken ct)
    {
        if (Install() != InstallKind.GlobalTool)
        {
            return null;
        }

        async Task<IReadOnlyList<InstallProcess>> Others() => await ListOthersAsync(restart, ct).ConfigureAwait(false);

        var others = await Others().ConfigureAwait(false);
        if (others.Count == 0)
        {
            return null;
        }

        log($"Other Autopilot programs of this install are running and hold its files ({others.Count}):");
        foreach (var other in others)
        {
            log("  " + other.Describe());
        }

        var limit = _options.ProcessWait;
        log($"Waiting up to {Minutes(limit)} for them to end. They are not stopped.");
        var waited = TimeSpan.Zero;
        var delay = _options.Delay ?? ((span, token) => Task.Delay(span, token));
        while (others.Count > 0 && waited < limit)
        {
            var step = _options.ProcessPoll < limit - waited ? _options.ProcessPoll : limit - waited;
            await delay(step, ct).ConfigureAwait(false);
            waited += step;
            var now = await Others().ConfigureAwait(false);
            if (now.Count > 0 && now.Count != others.Count)
            {
                log($"Still running: {string.Join(", ", now.Select(p => p.Pid))}");
            }

            others = now;
        }

        if (others.Count == 0)
        {
            log("They have ended. Installing now.");
            return null;
        }

        return new UpdateResult(UpdateState.Refused,
            $"Nothing was installed: after {Minutes(limit)} these Autopilot programs still run from this install and hold its files: "
            + string.Join("; ", others.Select(o => o.Describe()))
            + ". Autopilot does not stop them. Let them finish (or stop them yourself), then run the update again.");
    }

    /// <summary>
    /// Runs the install. When it fails and Autopilot programs of this install are running (one may have started after the
    /// first look and now holds files), names them, waits for them to end and tries again, at most <see cref="MaxInstallTries"/>
    /// times in all. Never stops a program. A failure with nobody to blame goes on to the rollback at once.
    /// </summary>
    private async Task<RunOutcome> InstallWithRetryAsync(Func<Task<RunOutcome>> install, UpdateRestart? restart, Action<string> log, CancellationToken ct)
    {
        var outcome = await install().ConfigureAwait(false);
        for (var attempt = 1; outcome.ExitCode != 0 && attempt < MaxInstallTries; attempt++)
        {
            log($"The install failed (exit code {outcome.ExitCode}). Looking for Autopilot programs that started meanwhile.");
            var found = (await ListOthersAsync(restart, ct).ConfigureAwait(false)).Count > 0;
            if (await WaitForOthersAsync(restart, log, ct).ConfigureAwait(false) is { } || !found)
            {
                break;
            }

            log("Trying the install again.");
            outcome = await install().ConfigureAwait(false);
        }

        return outcome;
    }

    private const int MaxInstallTries = 3;

    /// <summary>The running Autopilot programs of this install other than this one and the UI the update stops itself.</summary>
    private async Task<IReadOnlyList<InstallProcess>> ListOthersAsync(UpdateRestart? restart, CancellationToken ct)
    {
        var own = _options.OwnPid ?? Environment.ProcessId;
        var lister = _options.Processes ?? new SystemInstallProcessLister();
        return [.. (await lister.ListAsync(_options.ToolsFolderOrDefault(), ct).ConfigureAwait(false)).Where(p => p.Pid != own && p.Pid != restart?.StopPid)];
    }

    private static string Minutes(TimeSpan span) => span.TotalMinutes >= 1 ? $"{span.TotalMinutes:0.#} minutes" : $"{span.TotalSeconds:0} seconds";

    /// <summary>Reads the log of the last update, and its result line if it has one.</summary>
    public UpdateProgress ReadProgress()
    {
        if (!File.Exists(LogPath))
        {
            return new UpdateProgress([], null);
        }

        string[] lines;
        try
        {
            // The update adds lines while the page reads them. File.ReadAllLines would not let it write meanwhile,
            // and the update would then fail with "the file is being used by another process".
            using var stream = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            lines = reader.ReadToEnd().ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (IOException)
        {
            return new UpdateProgress([], null);
        }

        var result = lines.LastOrDefault(l => l.StartsWith(ResultPrefix, StringComparison.Ordinal));
        return new UpdateProgress([.. lines.Where(l => !l.StartsWith(ResultPrefix, StringComparison.Ordinal)).TakeLast(200)], result?[ResultPrefix.Length..]);
    }

    // ---------- steps ----------

    private static readonly string[] FeedArguments = ["tool", "update", "--global", "Autopilot", "--add-source", PackageFeedOptions.SourceUrl];

    private static string[] UpdateArguments(string version, string folder) =>
        ["tool", "update", "--global", "Autopilot", "--version", version, "--add-source", folder, "--allow-downgrade"];

    /// <summary>Copies the package of the running version out of the tool store, so a failed update can go back to it.</summary>
    private (string Version, string Folder)? SavePrevious(string version, Action<string> log)
    {
        var name = "autopilot";
        var source = Path.Combine(_options.ToolsFolderOrDefault(), ".store", name, version, name, version, $"{name}.{version}.nupkg");
        if (!File.Exists(source))
        {
            log($"The package of {version} is not in the tool store; a failed update cannot be rolled back from a copy.");
            return null;
        }

        var folder = Path.Combine(UpdatesFolder, "previous");
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }

        Directory.CreateDirectory(folder);
        File.Copy(source, Path.Combine(folder, $"Autopilot.{version}.nupkg"));
        log($"Kept the package of {version} to go back to.");
        return (version, folder);
    }

    private async Task<UpdateResult> RollBackAsync((string Version, string Folder)? previous, string command, Action<string> log, CancellationToken ct)
    {
        var list = await _options.Runner.RunAsync("dotnet", ["tool", "list", "--global"], UpdatesFolder, ct).ConfigureAwait(false);
        var installed = InstalledVersion(list.Output);
        if (installed is not null && installed == Current.Number)
        {
            return new UpdateResult(UpdateState.RolledBack, $"The update failed. Autopilot {Current.Number} is still installed and nothing else changed. To try again by hand: {command}");
        }

        if (previous is not { } back)
        {
            return new UpdateResult(UpdateState.Failed, $"The update failed and Autopilot {Current.Number} could not be confirmed. Install it again with: {command}");
        }

        var restore = CommandFor(back.Version, back.Folder);
        log("Putting the previous version back: " + restore);
        var run = await _options.Runner.RunAsync("dotnet", UpdateArguments(back.Version, back.Folder), UpdatesFolder, ct).ConfigureAwait(false);
        LogOutput(run.Output, log);
        return run.ExitCode == 0
            ? new UpdateResult(UpdateState.RolledBack, $"The update failed and Autopilot {back.Version} is installed again.")
            : new UpdateResult(UpdateState.Failed, $"The update failed and the previous version could not be put back. Run: {restore}");
    }

    /// <summary>The version of the global tool Autopilot in the output of <c>dotnet tool list --global</c>.</summary>
    public static string? InstalledVersion(string output)
    {
        foreach (var line in output.ReplaceLineEndings("\n").Split('\n'))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[0].Equals("autopilot", StringComparison.OrdinalIgnoreCase))
            {
                var plus = parts[1].IndexOf('+', StringComparison.Ordinal);
                return plus >= 0 ? parts[1][..plus] : parts[1];
            }
        }

        return null;
    }

    private static void LogOutput(string output, Action<string> log)
    {
        foreach (var line in output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            log(line.TrimEnd());
        }
    }

    // ---------- Windows: a script that finishes the update once this program has exited ----------

    private UpdateResult Defer(string version, string? folder, (string Version, string Folder)? previous, UpdateRestart? restart, string command, Action<string> log)
    {
        var script = Path.Combine(UpdatesFolder, "update.cmd");
        var unsafeText = new[] { UpdatesFolder, folder ?? string.Empty, previous?.Folder ?? string.Empty }.Any(p => p.Contains('%', StringComparison.Ordinal) || p.Contains('^', StringComparison.Ordinal) || p.Contains('!', StringComparison.Ordinal));
        if (unsafeText)
        {
            return new UpdateResult(UpdateState.Manual, "The update folder has a character a script cannot handle (% ^ !). The package is built. Close Autopilot, then run:", command);
        }

        File.WriteAllText(script, Script(version, folder, previous, restart, _options.OwnPid ?? Environment.ProcessId, LogPath), new UTF8Encoding(false));
        (_options.Launcher ?? new DetachedProcessLauncher()).Launch("cmd.exe", ["/c", script], UpdatesFolder);
        log("Autopilot closes now. The update finishes in the background and the log is " + LogPath);
        return new UpdateResult(UpdateState.Scheduled, $"{Label(version, folder)} is being installed. Autopilot closes for a moment and starts again.");
    }

    /// <summary>The text of the helper script: wait for the program to exit, update, go back on failure, start the UI.</summary>
    public static string Script(string version, string? folder, (string Version, string Folder)? previous, UpdateRestart? restart, int pid, string logPath)
    {
        var text = new StringBuilder();
        text.AppendLine("@echo off");
        text.AppendLine("setlocal");
        text.AppendLine($"set \"LOG={logPath}\"");
        text.AppendLine("set /a tries=0");
        text.AppendLine(":wait");
        text.AppendLine($"tasklist /FI \"PID eq {pid}\" 2>nul | find \" {pid} \" >nul");
        text.AppendLine("if errorlevel 1 goto run");
        text.AppendLine("set /a tries+=1");
        text.AppendLine("if %tries% GEQ 60 goto run");
        text.AppendLine("timeout /t 1 /nobreak >nul");
        text.AppendLine("goto wait");
        text.AppendLine(":run");
        if (restart?.StopPid is { } stop)
        {
            text.AppendLine($">>\"%LOG%\" echo Stopping the running Autopilot UI (process {stop})");
            text.AppendLine($"taskkill /PID {stop} /T /F >>\"%LOG%\" 2>&1");
        }

        text.AppendLine("set /a fails=0");
        text.AppendLine(":install");
        text.AppendLine($">>\"%LOG%\" echo Running: {CommandFor(version, folder)}");
        text.AppendLine(folder is null
            ? $"{FeedCommand} >>\"%LOG%\" 2>&1"
            : $"dotnet tool update --global Autopilot --version {version} --add-source \"{folder}\" --allow-downgrade >>\"%LOG%\" 2>&1");
        text.AppendLine("if not errorlevel 1 goto installed");
        text.AppendLine("set /a fails+=1");
        text.AppendLine("if %fails% GEQ 3 goto failed");
        text.AppendLine(">>\"%LOG%\" echo The install failed. Another Autopilot program may have started and hold files. Waiting 20 seconds, then trying again.");
        text.AppendLine("timeout /t 20 /nobreak >nul");
        text.AppendLine("goto install");
        text.AppendLine(":installed");
        text.AppendLine($">>\"%LOG%\" echo {ResultPrefix}updated {Label(version, folder)} is installed.");
        text.AppendLine("goto restart");
        text.AppendLine(":failed");
        if (previous is { } back)
        {
            text.AppendLine($">>\"%LOG%\" echo The update failed. Putting {back.Version} back.");
            text.AppendLine($"dotnet tool update --global Autopilot --version {back.Version} --add-source \"{back.Folder}\" --allow-downgrade >>\"%LOG%\" 2>&1");
            text.AppendLine("if errorlevel 1 goto lost");
            text.AppendLine($">>\"%LOG%\" echo {ResultPrefix}rollback The update failed and Autopilot {back.Version} is installed again.");
            text.AppendLine("goto restart");
            text.AppendLine(":lost");
            text.AppendLine($">>\"%LOG%\" echo {ResultPrefix}failed The update failed and the previous version could not be put back. Run: {CommandFor(back.Version, back.Folder)}");
        }
        else
        {
            text.AppendLine($">>\"%LOG%\" echo {ResultPrefix}failed The update failed and no copy of the previous version was kept. Install it again with: {CommandFor(version, folder)}");
        }

        text.AppendLine(":restart");
        if (restart is { } ui)
        {
            if (ui.File.Length > 0)
            {
                text.AppendLine($"start \"\" {string.Join(' ', new[] { ui.File }.Concat(ui.Arguments).Select(Quote))}");
            }

            foreach (var run in ui.AlsoStart ?? [])
            {
                if (run.IsStartScript)
                {
                    AppendStartScript(text, run);
                    continue;
                }

                text.AppendLine($">>\"%LOG%\" echo Starting the pool run again: {run.Line}");
                text.AppendLine($"pushd \"{run.WorkingDirectory}\"");
                text.AppendLine($"start \"\" {run.Line}");
                text.AppendLine("popd");
            }
        }

        return text.ToString().ReplaceLineEndings("\r\n");
    }

    private static void AppendStartScript(StringBuilder text, PoolRunCommand run)
    {
        static string Escape(string path) => path.Replace("%", "%%", StringComparison.Ordinal);
        var script = Escape(run.File);
        text.AppendLine($">>\"%LOG%\" echo Starting the pool run again: \"{script}\"");
        text.AppendLine($"pushd \"{Escape(run.WorkingDirectory)}\"");
        // cmd.exe would look for bare program names in the repository, the current folder, first.
        text.AppendLine("set \"NoDefaultCurrentDirectoryInExePath=1\"");
        // 'start' on a batch file drops the quotes of a path with these characters; '@' first keeps them.
        text.AppendLine(run.File.AsSpan().IndexOfAny("&()^") < 0
            ? $"start \"\" \"{script}\""
            : $"start \"\" \"%ComSpec%\" /d /c @\"{script}\"");
        text.AppendLine("set \"NoDefaultCurrentDirectoryInExePath=\"");
        text.AppendLine("popd");
    }

    /// <summary>
    /// The version of a clone build from the highest stable tag <c>vX.Y.Z</c> reachable from HEAD: the tag's number at the tag
    /// itself, else <c>X.Y.(Z+1)-main.&lt;commits since the tag&gt;</c>. Null when there is no such tag or git fails.
    /// </summary>
    private static async Task<string?> TaggedCloneVersionAsync(string clone, Func<string, IReadOnlyList<string>, string, Task<RunOutcome>> Run)
    {
        var tags = await Run("git", ["tag", "--merged", "HEAD", "--list", "v*"], clone).ConfigureAwait(false);
        if (tags.ExitCode != 0)
        {
            return null;
        }

        (int Major, int Minor, int Patch)? best = null;
        foreach (var line in tags.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = System.Text.RegularExpressions.Regex.Match(line, @"^v(\d+)\.(\d+)\.(\d+)$");
            if (!match.Success
                || !int.TryParse(match.Groups[1].Value, out var major)
                || !int.TryParse(match.Groups[2].Value, out var minor)
                || !int.TryParse(match.Groups[3].Value, out var patch))
            {
                continue;
            }

            if (best is null || (major, minor, patch).CompareTo(best.Value) > 0)
            {
                best = (major, minor, patch);
            }
        }

        if (best is not { } tag)
        {
            return null;
        }

        var count = await Run("git", ["rev-list", "--count", $"v{tag.Major}.{tag.Minor}.{tag.Patch}..HEAD"], clone).ConfigureAwait(false);
        var text = count.Output.Trim();
        if (count.ExitCode != 0 || text.Length == 0 || !text.All(char.IsAsciiDigit) || !int.TryParse(text, out var since))
        {
            return null;
        }

        return since == 0
            ? $"{tag.Major}.{tag.Minor}.{tag.Patch}"
            : $"{tag.Major}.{tag.Minor}.{tag.Patch + 1}-main.{since}";
    }

    /// <summary>
    /// The base number from <c>Directory.Build.props</c> of the pulled clone, so an install that started at 0.1.0 follows the
    /// number the repository now has. Falls back to the running build's number when the file has none.
    /// </summary>
    private string CloneBaseNumber(string clone)
    {
        try
        {
            var props = Path.Combine(clone, "Directory.Build.props");
            if (File.Exists(props))
            {
                var match = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(props), @"<Version[^>]*>\s*(\d+\.\d+\.\d+)\s*</Version>");
                if (match.Success)
                {
                    return match.Groups[1].Value;
                }
            }
        }
        catch (IOException)
        {
            // An unreadable props file means no version there: the current base number is used below.
        }
        catch (UnauthorizedAccessException)
        {
            // Same as an unreadable file: fall back to the current base number.
        }

        return Current.BaseNumber;
    }

    private static string Quote(string part) => part.Length > 0 && part.All(c => !char.IsWhiteSpace(c) && c != '"') ? part : "\"" + part + "\"";
}
