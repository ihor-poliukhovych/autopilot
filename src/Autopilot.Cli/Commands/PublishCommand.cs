using System.CommandLine;
using Autopilot.Core.Config;
using Autopilot.Core.PullRequests;

namespace Autopilot.Cli.Commands;

/// <summary>
/// <c>publish &lt;id&gt;</c>: publishes the existing local draft of a task whose gate passed, with the project's current publisher
/// (task 1134, ADR 0223). It pushes the branch and opens one pull request; a second call changes nothing. <c>publish --waiting</c>
/// publishes every waiting local draft.
/// </summary>
public static class PublishCommand
{
    public static Command Create(ProjectOptions projectOption, CliContext context)
    {
        var id = new Argument<string?>("id") { Description = "The task whose local draft is published. Leave out with --waiting.", Arity = ArgumentArity.ZeroOrOne };
        var waiting = new Option<bool>("--waiting") { Description = "Publish every waiting local draft of the project." };
        var command = new Command("publish", "Publish the existing local draft of a task with the current publisher (push the branch, open one pull request).")
        {
            id,
            waiting,
        };
        command.SetAction(async (parse, ct) =>
        {
            var target = projectOption.Resolve(parse);
            var config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
            var service = ProjectServices.CreateDraftPublishService(target.RepoRoot, config, target.DataFolder, target.LocalTasks, context.GitHubRun);
            var taskId = parse.GetValue(id);
            if (parse.GetValue(waiting))
            {
                var outcomes = await service.PublishWaitingAsync(ct).ConfigureAwait(false);
                foreach (var outcome in outcomes)
                {
                    await context.Out.WriteLineAsync(outcome.Message).ConfigureAwait(false);
                }

                await context.Out.WriteLineAsync(DraftPublishService.Summary(outcomes)).ConfigureAwait(false);
                return outcomes.Any(o => o.Status == DraftPublishStatus.Failed) ? ExitCodes.Failure : ExitCodes.Ok;
            }

            if (string.IsNullOrWhiteSpace(taskId))
            {
                throw new UsageException("Give the task id, or --waiting to publish every waiting draft.");
            }

            var result = await service.PublishAsync(taskId, ct).ConfigureAwait(false);
            await (result.Status is DraftPublishStatus.Published or DraftPublishStatus.AlreadyPublished ? context.Out : context.Error).WriteLineAsync(result.Message).ConfigureAwait(false);
            return result.Status is DraftPublishStatus.Published or DraftPublishStatus.AlreadyPublished ? ExitCodes.Ok : ExitCodes.Failure;
        });

        return command;
    }
}
