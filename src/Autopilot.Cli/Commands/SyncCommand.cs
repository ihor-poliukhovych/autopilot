using System.CommandLine;
using Autopilot.Core.Local;
using Autopilot.Core.Sync;

namespace Autopilot.Cli.Commands;

/// <summary><c>sync log</c>: the last deliveries of the sync command with event, task, exit code, time and result.</summary>
public static class SyncCommand
{
    public static Command Create(ProjectOptions projectOption, CliContext context)
    {
        var limit = new Option<int>("--limit") { Description = "How many deliveries to list (newest first).", DefaultValueFactory = _ => 20 };
        var log = new Command("log", "List the last deliveries of the sync.onChange command: event, task, exit code, time and result.") { limit };
        log.SetAction(async (parse, _) =>
        {
            var target = projectOption.Resolve(parse);
            var outbox = new SyncOutbox(ProjectPaths.SyncOutboxFolder(target.RepoRoot, target.DataFolder));
            var entries = SyncLog.Last(outbox, parse.GetValue(limit),
                target is { Project: { } project, Workspace: { } workspace } ? new Autopilot.Core.Tasks.LocalTaskService(workspace, project.Key) : null);
            await context.Out.WriteLineAsync(SyncLog.Format(entries)).ConfigureAwait(false);
            return ExitCodes.Ok;
        });

        var writeBackLimit = new Option<int>("--limit") { Description = "How many write-backs to list (newest first).", DefaultValueFactory = _ => 20 };
        var writeBack = new Command("write-back", "List the last tracker write-backs (sync.writeBack): event, task, tracker item, result (sent, preview, pending, failing or refused) and what was written.") { writeBackLimit };
        writeBack.SetAction(async (parse, _) =>
        {
            var target = projectOption.Resolve(parse);
            var outbox = new SyncOutbox(ProjectPaths.WriteBackOutboxFolder(target.RepoRoot, target.DataFolder));
            await context.Out.WriteLineAsync(WriteBackLog.Format(WriteBackLog.Last(outbox, parse.GetValue(writeBackLimit)))).ConfigureAwait(false);
            return ExitCodes.Ok;
        });

        return new Command("sync", "Outbound sync of task events to another system.") { log, writeBack };
    }
}
