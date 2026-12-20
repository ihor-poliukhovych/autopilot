using System.CommandLine;
using Autopilot.Core.Config;
using Autopilot.Core.PullRequests;
using Autopilot.Core.Runs;

namespace Autopilot.Cli.Commands;

/// <summary>
/// <c>autopilot publish &lt;id&gt;</c> (task 1134, ADR 0229): publishes the local draft of a task whose gate passed through the
/// current publisher: pushes the branch and opens one pull request. A second call changes nothing.
/// </summary>
public static class PublishCommand
{
    public static Command Create(ProjectOptions projectOption, CliContext context)
    {
        var id = new Argument<string>("id") { Description = "The task number." };
        var command = new Command("publish", "Publish the local draft of a task with a passed gate through the current publisher (push the branch, open one pull request). Refuses when the publisher is local.") { id };
        command.SetAction(async (parse, ct) =>
        {
            var target = projectOption.Resolve(parse);
            var (project, workspace) = target.RequireRegistered();
            var config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
            var service = new DraftPublishing(target.RepoRoot, target.DataFolder, config, new RunStore(workspace, project.Key), workspace, project.Key, target.LocalTasks, context.GitHubRun,
                Autopilot.Core.Pool.IntegrationService.IntegratedTaskIds(workspace, project.Key, new Autopilot.Core.Git.GitClient(target.RepoRoot), config, Autopilot.Core.Git.GitClient.DefaultWorktreeRoot(target.RepoRoot)));
            var outcome = await service.PublishAsync(parse.GetRequiredValue(id).TrimStart('#'), ct).ConfigureAwait(false);
            if (outcome.Status is DraftPublishStatus.Published or DraftPublishStatus.AlreadyPublished)
            {
                await context.Out.WriteLineAsync(outcome.Message).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            await context.Error.WriteLineAsync(outcome.Message).ConfigureAwait(false);
            return outcome.Status == DraftPublishStatus.Refused ? ExitCodes.Usage : ExitCodes.Failure;
        });
        return command;
    }
}
