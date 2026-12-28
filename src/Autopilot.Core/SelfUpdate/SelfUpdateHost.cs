using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Jobs;
using Autopilot.Core.Pool;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Updates;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.SelfUpdate;

/// <summary>What the real host needs that only the command line knows (the UI's pid file, the port).</summary>
public sealed class SelfUpdateHostOptions
{
    /// <summary>The clone of the repository whose <c>origin/main</c> is built.</summary>
    public required string Repository { get; init; }

    public required IUpdateRunner Runner { get; init; }

    public required IJobLauncher Launcher { get; init; }

    public required IProcessKiller Killer { get; init; }

    public required IScheduler Scheduler { get; init; }

    /// <summary>Stops the running UI; true when one ran.</summary>
    public required Func<bool> StopUi { get; init; }

    public required int UiPort { get; init; }

    public HttpClient? Http { get; init; }

    /// <summary>How long the running tasks may take to finish before their work is saved and the pool is stopped.</summary>
    public TimeSpan TaskWait { get; init; } = TimeSpan.FromMinutes(90);

    public Func<int, bool> IsProcessAlive { get; init; } = ProjectRunLock.IsAlive;

    public Func<DateTimeOffset> Now { get; init; } = () => TimeProvider.System.GetUtcNow();
}

/// <summary>The real <see cref="ISelfUpdateHost"/>: git, <c>gh</c>, <c>dotnet publish</c>, the pool coordinator, WMI process start.</summary>
public sealed partial class SelfUpdateHost(Workspace.Workspace workspace, SelfUpdateHostOptions options) : ISelfUpdateHost
{
    private const string MigrationsPath = "src/Autopilot.Core/Workspace/Migrations/";

    private readonly PoolUpdateCoordinator _coordinator = new(workspace, new PoolUpdateOptions { Launcher = options.Launcher, Killer = options.Killer, IsProcessAlive = options.IsProcessAlive, Now = options.Now });

    public int CurrentMigrationVersion => Workspace.Workspace.LatestVersion;

    private Task<RunOutcome> Run(string file, IReadOnlyList<string> args, string cwd, CancellationToken ct) => options.Runner.RunAsync(file, args, cwd, ct);

    public async Task<string?> FetchRemoteHeadAsync(CancellationToken ct)
    {
        var fetch = await Run("git", ["fetch", "origin", "main"], options.Repository, ct).ConfigureAwait(false);
        if (fetch.ExitCode != 0)
        {
            return null;
        }

        var head = await Run("git", ["rev-parse", "origin/main"], options.Repository, ct).ConfigureAwait(false);
        var sha = head.Output.Trim();
        return head.ExitCode == 0 && ShaPattern().IsMatch(sha) ? sha : null;
    }

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex ShaPattern();

    public async Task<CiState> CiStateAsync(string sha, CancellationToken ct)
    {
        var run = await Run("gh", ["api", $"repos/{{owner}}/{{repo}}/commits/{sha}/check-runs", "--jq", "[.check_runs[] | {c: .conclusion, s: .status}]"], options.Repository, ct).ConfigureAwait(false);
        if (run.ExitCode != 0)
        {
            return CiState.Unknown;
        }

        try
        {
            using var doc = JsonDocument.Parse(run.Output);
            var runs = doc.RootElement.EnumerateArray().ToList();
            if (runs.Count == 0)
            {
                return CiState.Unknown;
            }

            if (runs.Any(r => r.GetProperty("s").GetString() != "completed"))
            {
                return CiState.NotGreen; // still running: wait for the next check
            }

            return runs.All(r => r.GetProperty("c").GetString() is "success" or "skipped" or "neutral") ? CiState.Green : CiState.NotGreen;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return CiState.Unknown;
        }
    }

    public async Task<bool> VerifyLocallyAsync(string sha, Action<string> log, CancellationToken ct)
    {
        return await InWorktreeAsync(sha, log, async folder =>
        {
            foreach (var args in new[] { new[] { "build", "-c", "Release" }, ["test", "-c", "Release", "--filter", "Category!=E2E"] })
            {
                log("> dotnet " + string.Join(' ', args));
                if ((await Run("dotnet", args, folder, ct).ConfigureAwait(false)).ExitCode != 0)
                {
                    return false;
                }
            }

            return true;
        }, ct).ConfigureAwait(false);
    }

    public async Task<int> MigrationVersionAsync(string sha, CancellationToken ct)
    {
        var run = await Run("git", ["ls-tree", "--name-only", sha, MigrationsPath], options.Repository, ct).ConfigureAwait(false);
        return run.ExitCode != 0
            ? int.MaxValue // unknown: treat as "has a migration" so a rollback is not promised
            : run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(l => Path.GetFileName(l)).Select(n => int.TryParse(n.AsSpan(0, Math.Min(3, n.Length)), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0).DefaultIfEmpty(0).Max();
    }

    public async Task<bool> PublishAsync(string sha, string folder, Action<string> log, CancellationToken ct)
    {
        var building = folder + ".building";
        return await InWorktreeAsync(sha, log, async tree =>
        {
            var args = new[] { "publish", Path.Combine("src", "Autopilot.Cli"), "-c", "Release", "-o", building, "-p:SourceRevisionId=" + sha };
            log("> dotnet " + string.Join(' ', args));
            var run = await Run("dotnet", args, tree, ct).ConfigureAwait(false);
            if (run.ExitCode != 0)
            {
                log(run.Output);
                TryDelete(building);
                return false;
            }

            Directory.Move(building, folder);
            return true;
        }, ct).ConfigureAwait(false);
    }

    private async Task<bool> InWorktreeAsync(string sha, Action<string> log, Func<string, Task<bool>> work, CancellationToken ct)
    {
        var tree = Path.Combine(Path.GetTempPath(), "autopilot-self-update-" + sha[..7]);
        TryDelete(tree);
        var add = await Run("git", ["worktree", "add", "--detach", tree, sha], options.Repository, ct).ConfigureAwait(false);
        if (add.ExitCode != 0)
        {
            log("git worktree add failed: " + add.Output);
            return false;
        }

        try
        {
            return await work(tree).ConfigureAwait(false);
        }
        finally
        {
            await Run("git", ["worktree", "remove", "--force", tree], options.Repository, CancellationToken.None).ConfigureAwait(false);
            TryDelete(tree);
        }
    }

    private static void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // a leftover folder is harmless; the next run removes it first
        }
    }

    public async Task<PoolStop?> StopPoolsAsync(Action<string> log, CancellationToken ct)
    {
        var running = _coordinator.Running();
        var paused = _coordinator.Pause(running, log);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(options.TaskWait);
        var done = await _coordinator.WaitAsync(log, null, wait.Token).ConfigureAwait(false);
        if (!done && !ct.IsCancellationRequested)
        {
            log("The tasks did not finish in time; stopping the agents (their work is saved).");
            done = await _coordinator.StopAsync(paused, log, null, ct).ConfigureAwait(false) && await _coordinator.WaitAsync(log, null, ct).ConfigureAwait(false);
        }

        if (!done)
        {
            _coordinator.Restore(paused, log, launch: false);
            return null;
        }

        // A pool with a start script is not started with the new build's program, and keeps its pause (ADR 0293).
        var ours = paused.Where(p => !p.WasPaused && !_coordinator.HoldIfStartScript(p, log)).ToList();
        return new PoolStop([.. ours.Where(p => p.Command is not null).Select(p => p.Command!)], [.. ours.Select(p => p.Key)]);
    }

    public void ResumePools(PoolStop stop, Action<string> log)
    {
        foreach (var key in stop.PausedByUpdate)
        {
            var state = new PoolStateStore(workspace, key);
            if (state.PersonPausedOverUpdate())
            {
                log($"A person paused the pool of project {key} during the update, so it stays paused.");
                continue;
            }

            state.Resume();
            log($"Lifted the pause of project {key}.");
        }
    }

    public Task<bool> StopUiAsync(Action<string> log, CancellationToken ct)
    {
        var was = options.StopUi();
        log(was ? "Stopped the UI." : "No UI was running.");
        return Task.FromResult(was);
    }

    public StartedProcess StartPool(string exe, PoolRunCommand command, Action<string> log)
    {
        var args = command.Arguments.ToList();
        return Start(exe, args, command.WorkingDirectory, "pool " + string.Join(' ', args), log);
    }

    public StartedProcess StartUi(string exe, Action<string> log) =>
        Start(exe, ["ui", "--port", options.UiPort.ToString(CultureInfo.InvariantCulture), "--no-open", "--quiet", "--workspace", workspace.Root], options.Repository, "ui", log);

    private StartedProcess Start(string exe, IReadOnlyList<string> args, string cwd, string what, Action<string> log)
    {
        var folder = Path.Combine(workspace.Root, "self-update");
        Directory.CreateDirectory(folder);
        var name = Path.Combine(folder, $"start-{what.Split(' ')[0]}-{Path.GetFileName(Path.GetDirectoryName(exe))}.cmd");
        var logFile = Path.ChangeExtension(name, ".log");
        var line = string.Join(' ', new[] { exe }.Concat(args).Select(Quote)) + $" >> \"{logFile}\" 2>&1";
        if (OperatingSystem.IsWindows())
        {
            // Outside the Claude app container, and with its own console: started by WMI, not as a child of this process.
            File.WriteAllText(name, $"@echo off\r\nset AUTOPILOT_WORKSPACE={workspace.Root}\r\ncd /d \"{cwd}\"\r\n{line}\r\n");
            var pid = WmiCreate(name);
            log($"Started {what} from {exe} (process {pid}).");
            return new StartedProcess(pid, what);
        }

        var launched = options.Launcher.Launch(exe, args, cwd);
        log($"Started {what} from {exe} (process {launched}).");
        return new StartedProcess(launched, what);
    }

    private static int WmiCreate(string script)
    {
        var command = "(Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{CommandLine='cmd.exe /c \"" + script.Replace("'", "''", StringComparison.Ordinal) + "\"'}).ProcessId";
        var info = new System.Diagnostics.ProcessStartInfo("powershell.exe") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-Command");
        info.ArgumentList.Add(command);
        using var process = Autopilot.Core.Process.ProcessStarter.Start(info) ?? throw new InvalidOperationException("powershell could not be started.");
        var output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return int.TryParse(output, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0
            ? pid
            : throw new InvalidOperationException("The process could not be created: " + output);
    }

    private static string Quote(string part) => part.Length > 0 && part.All(c => !char.IsWhiteSpace(c) && c != '"') ? part : "\"" + part + "\"";

    public void Stop(IEnumerable<StartedProcess> processes, Action<string> log)
    {
        foreach (var process in processes)
        {
            log($"Stopping {process.What} (process {process.Pid}).");
            options.Killer.Kill(process.Pid);
        }
    }

    public async Task<bool> IsHealthyAsync(IReadOnlyList<StartedProcess> started, bool uiExpected, DateTimeOffset since, CancellationToken ct)
    {
        foreach (var pool in started.Where(s => s.What.StartsWith("pool", StringComparison.Ordinal)))
        {
            if (!options.IsProcessAlive(pool.Pid))
            {
                return false;
            }

            if (!PoolBeats(since))
            {
                return false;
            }
        }

        if (!uiExpected)
        {
            return true;
        }

        try
        {
            using var http = options.Http is null ? new HttpClient { Timeout = TimeSpan.FromSeconds(5) } : null;
            using var response = await (options.Http ?? http!).GetAsync($"http://127.0.0.1:{options.UiPort}/", ct).ConfigureAwait(false);
            return (int)response.StatusCode < 500;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private bool PoolBeats(DateTimeOffset since)
    {
        try
        {
            return new ProjectRegistry(workspace).List().Any(p => new PoolStateStore(workspace, p.Key).Beats().Any(b => b.At >= since && options.IsProcessAlive(b.Pid)));
        }
        catch (WorkspaceException)
        {
            // "The database is newer than this Autopilot understands": the new build opened it and ran its migration.
            // This old build cannot read the beats any more; the process being alive is all it can tell.
            return true;
        }
    }

    public async Task<int> RepointSchedulesAsync(string exe, Action<string> log, CancellationToken ct)
    {
        var count = 0;
        foreach (var project in new ProjectRegistry(workspace).List())
        {
            var program = string.Join(' ', new[] { exe, "--project", project.Key, "--workspace", workspace.Root }.Select(Quote));
            var store = new PromptScheduleStore(workspace, project.Key);
            var jobs = new PromptScheduleJobs(store, options.Scheduler, project.Key, program);
            foreach (var schedule in store.List().Where(s => s.Enabled))
            {
                await jobs.InstallAsync(schedule, ct).ConfigureAwait(false);
                log($"Schedule {schedule.Id} of project {project.Key} now runs {exe}.");
                count++;
            }
        }

        return count;
    }

    public void RecordEvent(string text)
    {
        try
        {
            foreach (var project in new ProjectRegistry(workspace).List())
            {
                var events = new PoolRunEventStore(workspace, project.Key);
                events.Append(events.LatestRunId() ?? "self-update", PoolRunEvent.SelfUpdate, options.Now(), null, text);
            }
        }
        catch (WorkspaceException)
        {
            // see PoolBeats: the log file has the same line
        }
    }
}
