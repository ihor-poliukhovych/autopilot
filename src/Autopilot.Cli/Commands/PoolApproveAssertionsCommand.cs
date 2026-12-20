using System.CommandLine;
using Autopilot.Core.Gate;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;

namespace Autopilot.Cli.Commands;

/// <summary>
/// <c>pool approve-assertions</c>: the second route (next to the Inbox button) to approve the assertion changes the gate held a task for
/// (ADR 0203). A person's command only: it is a direct child of <c>pool</c> and on no agent allow-list.
/// </summary>
internal static class PoolApproveAssertionsCommand
{
    public static Command Create(ProjectOptions options, CliContext context)
    {
        var id = new Argument<string>("id") { Description = "Task id." };
        var command = new Command("approve-assertions", "Approve the changed assertions of existing tests the gate held a parked task for (ADR 0203). A person's command: agents cannot run it. The task goes back to the gate.") { id };
        command.SetAction(async (parse, _) =>
        {
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var taskId = parse.GetRequiredValue(id);
            var tasks = new LocalTaskService(workspace, project.Key);
            if (!LocalTaskService.TryParseNumber(taskId, out var number) || tasks.Get(number) is null)
            {
                await context.Error.WriteLineAsync($"There is no task {taskId}.").ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            var state = new PoolStateStore(workspace, project.Key);
            var approvals = new AssertionApprovalStore(workspace.ProjectFolder(project.Key));
            var held = approvals.Pending(taskId);
            if (!state.Parked().Any(p => p.WorkItemId == taskId) || held is null)
            {
                await context.Error.WriteLineAsync($"Task {taskId} is not parked with assertion changes waiting for approval. Nothing changed.").ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            ParkedEndings.ApproveAssertionChanges(tasks, state, new PoolService(workspace, project.Key), approvals, number, LocalTaskService.DefaultAuthor(), DateTimeOffset.UtcNow);
            await context.Out.WriteLineAsync($"Approved {held.Changes.Count} assertion change(s) of task {taskId}; it is back in the pool for the gate.").ConfigureAwait(false);
            foreach (var c in held.Changes)
            {
                await context.Out.WriteLineAsync($"  {c.File}: {c.Old} -> {c.New}").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        return command;
    }
}
