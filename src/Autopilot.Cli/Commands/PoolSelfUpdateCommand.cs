using System.CommandLine;
using Autopilot.Core.SelfUpdate;
using Autopilot.Core.Updates;
using Autopilot.Core.Workspace;

namespace Autopilot.Cli.Commands;

/// <summary><c>autopilot pool self-update</c>: move the pool to a newer build: the newest release on NuGet.org, or main when this is a clone build (ADR 0067, 0196). Off unless <c>pool.selfUpdate</c> is on.</summary>
internal static class PoolSelfUpdateCommand
{
    public static Command Create(ProjectOptions options, CliContext context)
    {
        var on = new Option<bool>("--on") { Description = "Turn the self-update on (pool.selfUpdate)." };
        var off = new Option<bool>("--off") { Description = "Turn the self-update off." };
        var check = new Option<bool>("--check") { Description = "Only say whether an update would run (a newer, green main); build and stop nothing." };
        var clear = new Option<bool>("--clear") { Description = "A person has looked at the Inbox item of a blocked or rolled-back update: clear it, so the update may run again." };
        var command = new Command("self-update", "Move the pool to the newest release from NuGet.org (a clone build: a newer, green build of origin/main) between tasks, with a way back. Run it from the app folder of the running build (a schedule or a terminal), not from the UI.") { on, off, check, clear };
        command.SetAction(async (parse, ct) =>
        {
            var workspace = options.OpenWorkspace(parse);
            var store = new SelfUpdateStore(workspace.Root, new WorkspaceSettings(workspace));
            if (parse.GetValue(on) || parse.GetValue(off))
            {
                store.SetEnabled(parse.GetValue(on) && !parse.GetValue(off));
                await context.Out.WriteLineAsync("Self-update is " + (store.Enabled ? "on." : "off.")).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            if (parse.GetValue(clear))
            {
                store.ClearAlert();
                await context.Out.WriteLineAsync("Cleared. The self-update may run again.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            var service = new UpdateService(workspace, context.Updates);
            var source = service.Source;
            var feed = source == UpdateSource.Feed;
            var repository = feed ? workspace.Root : service.ResolveClone().Path;
            var exePath = Environment.ProcessPath;
            var sha = feed ? service.Current.Number : service.Current.Commit;
            if (repository is null || exePath is null || sha is null)
            {
                await context.Error.WriteLineAsync("This build does not know its clone or its commit; choose a clone with 'autopilot update --clone' first.").ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            var alive = context.IsProcessAlive ?? Autopilot.Core.Pool.ProjectRunLock.IsAlive;
            var pidPath = UiPidFile.PathFor(workspace.Root);
            var killer = context.ProcessKiller ?? new Autopilot.Core.Jobs.SingleProcessKiller();
            var hostOptions = new SelfUpdateHostOptions
            {
                Repository = repository,
                Runner = context.Updates?.Runner ?? new ProcessUpdateRunner(),
                Launcher = context.JobLauncher ?? new Autopilot.Core.Jobs.DetachedProcessLauncher(),
                Killer = killer,
                Scheduler = BackendCommands.SchedulerFor(context),
                UiPort = Autopilot.Web.UiAccess.ResolvePort(new WorkspaceSettings(workspace), null),
                IsProcessAlive = alive,
                StopUi = () =>
                {
                    if (UiPidFile.ReadRunning(pidPath, alive) is not { } ui)
                    {
                        return false;
                    }

                    if (!UiAutostart.IsUnit(context, ui.Pid) || !UiAutostart.UnitAsync(context, "stop").GetAwaiter().GetResult())
                    {
                        killer.Kill(ui.Pid);
                    }

                    var deadline = TimeProvider.System.GetUtcNow().UtcDateTime + TimeSpan.FromSeconds(30);
                    while (alive(ui.Pid) && TimeProvider.System.GetUtcNow().UtcDateTime < deadline)
                    {
                        Thread.Sleep(100);
                    }

                    UiPidFile.Delete(pidPath, ui.Pid);
                    return true;
                },
            };
            ISelfUpdateHost host = new SelfUpdateHost(workspace, hostOptions);
            if (feed)
            {
                host = new FeedSelfUpdateHost(host, new PackageFeed(context.Updates?.Http ?? new HttpClient(), service.PackageOptions), hostOptions.Runner, workspace.Root);
            }

            var updater = new PoolSelfUpdater(
                host,
                store,
                new SelfUpdateOptions { CurrentFolder = Path.GetDirectoryName(exePath)!, CurrentSha = sha, Source = source });
            var outcome = await updater.RunAsync(parse.GetValue(check), ct).ConfigureAwait(false);
            await context.Out.WriteLineAsync(outcome.Message).ConfigureAwait(false);
            return outcome.Result is SelfUpdateResult.Failed or SelfUpdateResult.MigrationBlocked or SelfUpdateResult.BuildFailed ? ExitCodes.Failure : ExitCodes.Ok;
        });
        return command;
    }
}
