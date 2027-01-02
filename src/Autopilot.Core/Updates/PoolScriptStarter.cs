using System.Globalization;
using Autopilot.Core.Jobs;
using Autopilot.Core.Pool;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Updates;

public enum ScriptStartOutcome
{
    Started,

    /// <summary>Another starter launched the script a moment ago, or its process is still alive.</summary>
    AlreadyStarting,

    /// <summary>The script was refused, could not be launched or failed at once: the pool is held paused.</summary>
    Refused,

    /// <summary>The settings could not be read: nothing was started and no pause was stored.</summary>
    Skipped,
}

public sealed record ScriptStart(ScriptStartOutcome Outcome, string Message, int? Pid, PoolStartScriptResult Script);

/// <summary>Starts a pool by its start script, the same way for every automatic start (ADR 0293).</summary>
public static class PoolScriptStarter
{
    /// <summary>How long a launched script is watched for a failure.</summary>
    private static readonly TimeSpan EarlyExit = TimeSpan.FromSeconds(3);

    /// <summary>How long a claim counts before the pid of the launched script is known.</summary>
    private static readonly TimeSpan Launching = TimeSpan.FromMinutes(1);

    /// <summary>The longest a live process keeps other starters away (a process id is reused after a while).</summary>
    private static readonly TimeSpan Claimed = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Null when the project sets no start script: the caller starts the plain pool run. <paramref name="beforeLaunch"/> runs
    /// only when the script is about to be launched (the update lifts its pause there).
    /// </summary>
    public static ScriptStart? TryStart(Workspace.Workspace workspace, string projectKey, string repository, IJobLauncher launcher,
        Func<int, bool> isProcessAlive, DateTimeOffset now, Action? beforeLaunch = null, PoolPause? replaceable = null, TimeSpan? claimedFor = null)
    {
        var script = PoolStartScript.Resolve(workspace, projectKey);
        if (script.IsPlain)
        {
            return null;
        }

        if (script.IsUnreadable)
        {
            return new ScriptStart(ScriptStartOutcome.Skipped, script.Refusal!, null, script);
        }

        var state = new PoolStateStore(workspace, projectKey);
        if (script.Path is not { } path)
        {
            state.HoldStart(script.Refusal!, now, replaceable);
            return new ScriptStart(ScriptStartOutcome.Refused, script.Refusal!, null, script);
        }

        var settings = new WorkspaceSettings(workspace);
        var claim = "pool.scriptStart." + projectKey;
        var mine = Claim(0, now);
        var old = settings.Get(claim);
        if (Holds(old, isProcessAlive, now, claimedFor ?? Claimed) || !settings.Swap(claim, old, mine))
        {
            beforeLaunch?.Invoke();
            return new ScriptStart(ScriptStartOutcome.AlreadyStarting, "The start script of this pool was launched a moment ago.", null, script);
        }

        try
        {
            beforeLaunch?.Invoke();
            var ranBefore = PoolRunCommandStore.Load(workspace, projectKey)?.Pid;
            var launched = launcher.LaunchScript(path, repository);
            var pid = launched.Pid;
            settings.Set(claim, Claim(pid, now));

            // A pool run records itself when it starts and holds the project lock while it goes: either means the script did its work.
            if (launched.ExitWithin(EarlyExit) is { } code and not 0
                && PoolRunCommandStore.Load(workspace, projectKey)?.Pid == ranBefore
                && new ProjectRunLock(workspace, isProcessAlive).Holder(projectKey) is not { Owner: PoolUpdateCoordinator.PoolRunOwner })
            {
                settings.Remove(claim);
                return Failed($"the start script {script.Setting} exited with code {code.ToString(CultureInfo.InvariantCulture)} before a pool run started");
            }

            return new ScriptStart(ScriptStartOutcome.Started, $"Started the pool of project {projectKey} with its start script.", pid, script);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            settings.Remove(claim);
            return Failed($"the start script {script.Setting} could not be launched ({ex.Message})");
        }

        ScriptStart Failed(string why)
        {
            state.HoldStart(why, now, replaceable);
            return new ScriptStart(ScriptStartOutcome.Refused, why, null, script with { Path = null, Refusal = why, ByHand = "\"" + path + "\"" });
        }
    }

    private static string Claim(int pid, DateTimeOffset at) =>
        pid.ToString(CultureInfo.InvariantCulture) + "|" + at.ToString("O", CultureInfo.InvariantCulture);

    private static bool Holds(string? claim, Func<int, bool> isProcessAlive, DateTimeOffset now, TimeSpan claimed) =>
        claim?.Split('|') is [var id, var stamp]
        && int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
        && DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
        && (pid == 0 ? now - at < Launching : now - at < claimed && isProcessAlive(pid));
}
