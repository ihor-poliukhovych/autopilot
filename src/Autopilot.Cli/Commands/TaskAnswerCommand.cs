using System.CommandLine;
using Autopilot.Cli;
using Autopilot.Core.Local;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Cli.Commands;

/// <summary>
/// <c>autopilot task answer &lt;id&gt; --option N [--note ...]</c> (issue 703): records the answer to the triage question the
/// Inbox shows, the same way the Inbox does, and triages the task again with it. An agent session that heard the decision
/// from a person records it in one step. Nothing is written to the tracker unless <c>--post</c> is given.
/// </summary>
public static class TaskAnswerCommand
{
    public static Command Create(ProjectOptions options, CliContext context)
    {
        var id = new Argument<string>("id") { Description = "Task number, such as 12 or #12 (on a tracker project the tracker's id)." };
        var option = new Option<int?>("--option") { Description = "The number of the option to pick, as the Inbox card numbers them (1 is option A)." };
        var note = new Option<string?>("--note") { Description = "A note that goes with the option, or the whole answer when no option is given." };
        var post = new Option<bool>("--post") { Description = "Also post the answer as a comment on the tracker item (Azure DevOps only). Off by default: the answer stays in Autopilot." };
        var noTriage = new Option<bool>("--no-triage") { Description = "Only record the answer; do not triage the task again." };
        var command = new Command("answer", "Answer the triage question of a task by option number, then triage it again with the answer. The answer is stored in Autopilot (as 'task comment' does); a tracker is written to only with --post.") { id, option, note, post, noTriage };
        command.SetAction(async (parse, ct) =>
        {
            var target = options.Resolve(parse);
            var (project, workspace) = target.RequireRegistered();
            var tasks = new LocalTaskService(workspace, project.Key);
            var given = parse.GetRequiredValue(id).TrimStart('#');
            // The Inbox card of a tracker project names the tracker's id, so that id finds the copy whatever tasks.numbers says.
            var number = project.TaskSource != ProjectRegistry.LocalSource && tasks.FindByExternalId(given) is { } byTracker
                ? byTracker.Number
                : tasks.ResolveNumber(LocalTaskService.TryParseNumber(given, out var parsed) ? parsed : throw new UsageException($"\"{given}\" is not a task number. Use a number such as 12."));
            var task = tasks.Get(number) ?? throw new UsageException($"There is no task {number} in project {project.Key}.");
            var pick = parse.GetValue(option);
            var extra = parse.GetValue(note);
            if (pick is null && string.IsNullOrWhiteSpace(extra))
            {
                throw new UsageException("Give --option N, --note \"...\", or both.");
            }

            var tracker = project.TaskSource != ProjectRegistry.LocalSource;
            var itemId = tracker ? task.ExternalId ?? throw new UsageException($"Task {number} is not a copy of a tracker item.") : task.Id;
            var adoId = 0;
            if (parse.GetValue(post) && !(tracker && project.TaskSource == ProjectRegistry.AzureDevOpsSource
                && int.TryParse(itemId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out adoId)))
            {
                throw new UsageException("--post works on an Azure DevOps project only.");
            }

            string answer;
            if (pick is { } n)
            {
                var stored = await new TriageStore(target.RepoRoot, target.DataFolder).LoadAsync(itemId, ct).ConfigureAwait(false);
                var question = TriageQuestion.Resolve(stored?.Reason ?? string.Empty, stored?.Options, stored?.Recommended);
                try { answer = TriageAnswer.Compose(question.Options, n, extra); }
                catch (ArgumentException ex) { throw new UsageException(ex.Message); }
            }
            else
            {
                answer = extra!.Trim();
            }

            TriageAnswer.Record(tasks, number, answer, LocalTaskService.DefaultAuthor(), tracker);
            await context.Out.WriteLineAsync($"Answered task {number}: {answer.Split('\n')[0]}").ConfigureAwait(false);

            var exit = ExitCodes.Ok;
            if (parse.GetValue(post))
            {
                exit = await AzureDevOpsWorkItemCommand.PostCommentAsync(options, context, parse, adoId, TriageAnswer.TrackerHtml(answer), ct).ConfigureAwait(false);
            }
            else if (tracker)
            {
                await context.Out.WriteLineAsync("The answer stays in Autopilot; nothing was written to the tracker (add --post to post it).").ConfigureAwait(false);
            }

            if (parse.GetValue(noTriage))
            {
                await context.Out.WriteLineAsync($"Triage was not run. Run: autopilot triage {itemId}{(tracker ? " --record local" : string.Empty)}").ConfigureAwait(false);
                return exit;
            }

            var triaged = await PipelineCommands.TriageInProcessAsync(target, itemId, tracker, null, context, ct).ConfigureAwait(false);
            return exit != ExitCodes.Ok ? exit : triaged;
        });
        return command;
    }
}
