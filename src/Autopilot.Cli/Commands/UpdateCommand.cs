using System.CommandLine;
using Autopilot.Core.Updates;

namespace Autopilot.Cli.Commands;

/// <summary>
/// <c>autopilot update</c>: compare the installed commit with the head of main on GitHub and, if main is ahead, pull it in the
/// clone this build came from, pack it and install it. <c>--check</c> only reports. It never runs by itself.
/// </summary>
public static class UpdateCommand
{
    public static Command Create(ProjectOptions projectOption, CliContext context)
    {
        var checkOnly = new Option<bool>("--check") { Description = "Only say whether main is ahead of this build. Installs nothing." };
        var clone = new Option<string?>("--clone") { Description = "The clone of the repository to update from. It is remembered in the workspace. Default: the clone this build came from." };
        var command = new Command("update", "Update Autopilot to the latest commit of main (git pull, dotnet pack, dotnet tool update in your clone). Sends no project or user data.") { checkOnly, clone };
        command.SetAction(async (parse, ct) =>
        {
            var workspace = projectOption.OpenWorkspace(parse);
            var service = new UpdateService(workspace, context.Updates ?? new UpdateOptions());
            if (parse.GetValue(clone) is { Length: > 0 } chosen)
            {
                service.Settings.SetClone(Path.GetFullPath(chosen));
            }

            var status = await service.StatusAsync(force: true, ct).ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Autopilot {status.Current.Display}").ConfigureAwait(false);
            if (status.Latest is not { } latest)
            {
                await context.Out.WriteLineAsync(status.Outcome == UpdateOutcome.Unknown
                    ? status.Current.Commit is null
                        ? "This build does not know its commit, so it cannot compare itself with main."
                        : "Could not reach GitHub (offline or rate limited). Try again later."
                    : "This is the latest commit of main.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            await context.Out.WriteLineAsync(latest.Behind is { } n
                ? $"{n} commit{(n == 1 ? string.Empty : "s")} behind main ({latest.HeadShort}). What's new: {latest.CompareUrl}"
                : $"main has moved on ({latest.HeadShort}). What's new: {latest.CompareUrl}").ConfigureAwait(false);
            foreach (var c in latest.Commits)
            {
                await context.Out.WriteLineAsync($"  {c.Sha} {c.Subject}").ConfigureAwait(false);
            }

            if (parse.GetValue(checkOnly))
            {
                await context.Out.WriteLineAsync("Run 'autopilot update' to install it.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            var (file, arguments) = ProgramLocation.Current(context);
            var uiPid = UiPidFile.ReadRunning(UiPidFile.PathFor(workspace.Root), context.IsProcessAlive)?.Pid;
            var restart = uiPid is null ? null : new UpdateRestart(file, [.. arguments, "ui", "--no-open", "--workspace", workspace.Root], uiPid);
            var result = await service.ApplyAsync(latest, line => context.Out.WriteLine(line), restart, ct).ConfigureAwait(false);
            await context.Out.WriteLineAsync(result.Message).ConfigureAwait(false);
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

            return result.State is UpdateState.Updated or UpdateState.Scheduled ? ExitCodes.Ok : ExitCodes.Failure;
        });
        return command;
    }
}
