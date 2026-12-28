using System.CommandLine;
using Autopilot.Core.Updates;

namespace Autopilot.Cli.Commands;

/// <summary>
/// <c>autopilot update</c>: install the newest release from NuGet.org when it is newer than this build. With
/// <c>--from-clone</c> (or <c>--clone</c>) it compares the installed commit with the head of main on GitHub and, if main is
/// ahead, pulls it in the clone this build came from, packs it and installs it. <c>--check</c> only reports. It never runs by itself.
/// </summary>
public static class UpdateCommand
{
    public static Command Create(ProjectOptions projectOption, CliContext context)
    {
        var checkOnly = new Option<bool>("--check") { Description = "Only say whether main is ahead of this build. Installs nothing." };
        var clone = new Option<string?>("--clone") { Description = "The clone of the repository to update from. It is remembered in the workspace. Default: the clone this build came from." };
        var fromClone = new Option<bool>("--from-clone") { Description = "Build the update from the head of main in your clone (git pull, dotnet pack) instead of installing the newest release from NuGet.org." };
        var fromFeed = new Option<bool>("--from-feed") { Description = "Update from NuGet.org and forget the clone remembered in the workspace (update.clone). Cannot be combined with --from-clone or --clone." };
        var wait = new Option<bool>("--wait") { Description = "While a pool runs: pause it, wait until the running agents end, update, then start the pool again." };
        var force = new Option<bool>("--force") { Description = "While a pool runs: stop the agents (their tasks start again from the last step they finished), update, then start the pool again. Waits for a merge in progress." };
        var command = new Command("update", "Update Autopilot to the newest release from NuGet.org (dotnet tool update). With --from-clone: to the latest commit of main, built in your clone. With --from-feed: from NuGet.org, and the remembered clone is forgotten. Sends no project or user data.") { checkOnly, clone, fromClone, fromFeed, wait, force };
        command.SetAction(async (parse, ct) =>
        {
            var chosenClone = parse.GetValue(clone) is { Length: > 0 } c0 ? c0 : null;
            if (parse.GetValue(fromFeed) && (parse.GetValue(fromClone) || chosenClone is not null))
            {
                await context.Error.WriteLineAsync("--from-feed cannot be combined with --from-clone or --clone.").ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            var workspace = projectOption.OpenWorkspace(parse);
            var options = context.Updates ?? new UpdateOptions();
            var back = parse.GetValue(fromFeed);
            var service = new UpdateService(workspace, options, back ? UpdateSource.Feed : parse.GetValue(fromClone) || chosenClone is not null ? UpdateSource.Clone : null);
            if (back)
            {
                service.Settings.SetClone(null);
            }

            if (chosenClone is not null)
            {
                service.Settings.SetClone(Path.GetFullPath(chosenClone));
            }

            var source = service.Source;

            UpdateInfo? latest;
            if (source == UpdateSource.Feed)
            {
                var current = service.Current;
                await context.Out.WriteLineAsync($"Autopilot {current.Display}").ConfigureAwait(false);
                if (service.Settings.DatabaseTooNew)
                {
                    await context.Out.WriteLineAsync("The workspace database is newer than this build, so its settings and pool state cannot be read; running pools are not checked.").ConfigureAwait(false);
                }

                var release = await service.LatestReleaseAsync(ct).ConfigureAwait(false);
                if (release is null)
                {
                    await context.Out.WriteLineAsync("Could not reach NuGet.org (offline, or no release has been published yet). Try again later.").ConfigureAwait(false);
                    return ExitCodes.Ok;
                }

                if (!PackageFeed.IsNewer(release, current))
                {
                    await context.Out.WriteLineAsync($"This is the latest release ({release}).").ConfigureAwait(false);
                    return ExitCodes.Ok;
                }

                var notes = UpdateService.ReleaseNotesUrl(release);
                await context.Out.WriteLineAsync($"Release {release} is available. What's new: {notes}").ConfigureAwait(false);
                latest = service.ReleaseInfo(release);
            }
            else
            {
                latest = await CloneCheckAsync(service, context, ct).ConfigureAwait(false);
                if (latest is null)
                {
                    return ExitCodes.Ok;
                }
            }

            if (parse.GetValue(checkOnly))
            {
                await context.Out.WriteLineAsync("Run 'autopilot update' to install it.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            return await ApplyAsync(parse, workspace, service, latest, context, wait, force, ct).ConfigureAwait(false);
        });
        return command;
    }

    /// <summary>The comparison of this build with main. Null (after saying why) when there is nothing to install.</summary>
    private static async Task<UpdateInfo?> CloneCheckAsync(UpdateService service, CliContext context, CancellationToken ct)
    {
        var status = await service.StatusAsync(force: true, ct).ConfigureAwait(false);
        await context.Out.WriteLineAsync($"Autopilot {status.Current.Display}").ConfigureAwait(false);
        if (service.Settings.DatabaseTooNew)
        {
            await context.Out.WriteLineAsync("The workspace database is newer than this build, so its settings and pool state cannot be read; running pools are not checked.").ConfigureAwait(false);
        }

        if (status.Latest is not { } latest)
        {
            await context.Out.WriteLineAsync(status.Outcome == UpdateOutcome.Unknown
                ? status.Current.Commit is null
                    ? "This build does not know its commit, so it cannot compare itself with main."
                    : "Could not reach GitHub (offline or rate limited). Try again later."
                : "This is the latest commit of main.").ConfigureAwait(false);
            return null;
        }

        await context.Out.WriteLineAsync(latest.Behind is { } n
            ? $"{n} commit{(n == 1 ? string.Empty : "s")} behind main ({latest.HeadShort}). What's new: {latest.CompareUrl}"
            : $"main has moved on ({latest.HeadShort}). What's new: {latest.CompareUrl}").ConfigureAwait(false);
        foreach (var c in latest.Commits)
        {
            await context.Out.WriteLineAsync($"  {c.Sha} {c.Subject}").ConfigureAwait(false);
        }

        return latest;
    }

    private static async Task<int> ApplyAsync(System.CommandLine.ParseResult parse, Autopilot.Core.Workspace.Workspace workspace, UpdateService service, UpdateInfo latest, CliContext context,
        Option<bool> wait, Option<bool> force, CancellationToken ct)
    {
        var (file, arguments) = ProgramLocation.Current(context);
        var uiPid = UiPidFile.ReadRunning(UiPidFile.PathFor(workspace.Root), context.IsProcessAlive)?.Pid;
        var restart = uiPid is null ? null : new UpdateRestart(file, [.. arguments, "ui", "--no-open", "--workspace", workspace.Root], uiPid);
        var mode = parse.GetValue(force) ? PoolUpdateMode.Stop : parse.GetValue(wait) ? PoolUpdateMode.Wait : PoolUpdateMode.Refuse;
        var coordinator = new PoolUpdateCoordinator(workspace, new PoolUpdateOptions
        {
            IsProcessAlive = context.Updates?.IsProcessAlive ?? context.IsProcessAlive ?? Autopilot.Core.Pool.ProjectRunLock.IsAlive,
            Now = context.Updates?.Now ?? (() => TimeProvider.System.GetUtcNow()),
            Launcher = context.JobLauncher ?? new Autopilot.Core.Jobs.DetachedProcessLauncher(),
            Killer = context.ProcessKiller ?? new Autopilot.Core.Jobs.ProcessTreeKiller(),
            Poll = context.Updates is null ? TimeSpan.FromSeconds(2) : TimeSpan.FromMilliseconds(10),
        });
        if (mode != PoolUpdateMode.Refuse && coordinator.Running().Count > 0
            && mode == PoolUpdateMode.Stop)
        {
            await context.Out.WriteLineAsync("--force: the running agents are stopped; their tasks start again from the last step they finished.").ConfigureAwait(false);
        }

        var outcome = await coordinator.ApplyAsync(service, latest, restart, mode, line => context.Out.WriteLine(line), null, ct).ConfigureAwait(false);
        var result = outcome.Result;
        await context.Out.WriteLineAsync(result.Message).ConfigureAwait(false);
        foreach (var pool in outcome.Pools.Where(p => !p.Restarted))
        {
            if (pool.Command is null)
            {
                await context.Out.WriteLineAsync($"The pool of project {pool.Key} is not running; the line above says why.").ConfigureAwait(false);
                continue;
            }

            await context.Out.WriteLineAsync($"The pool of project {pool.Key} is not running. Start it yourself:").ConfigureAwait(false);
            await context.Out.WriteLineAsync("  " + pool.Command).ConfigureAwait(false);
        }
        if (result.Command is not null)
        {
            foreach (var line in result.Command.ReplaceLineEndings("\n").Split('\n'))
            {
                await context.Out.WriteLineAsync("  " + line).ConfigureAwait(false);
            }
        }

        if (result.State == UpdateState.Updated && uiPid is not null)
        {
            (context.JobLauncher ?? new Autopilot.Core.Jobs.DetachedProcessLauncher()).Launch(file, [.. arguments, "ui", "restart", "--workspace", workspace.Root], workspace.Root);
            await context.Out.WriteLineAsync("The running UI is restarting with the new version.").ConfigureAwait(false);
        }

        if (result.State == UpdateState.Updated)
        {
            await ScheduledProgramChecks.ReportAfterUpdateAsync(workspace, context, file, ct).ConfigureAwait(false);
        }

        return result.State is UpdateState.Updated or UpdateState.Scheduled ? ExitCodes.Ok : ExitCodes.Failure;
    }
}
