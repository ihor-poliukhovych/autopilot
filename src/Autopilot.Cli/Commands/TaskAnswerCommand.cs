using System.CommandLine;
using Autopilot.Cli;
using Autopilot.Core;
using Autopilot.Core.Local;
using Autopilot.Core.Net;
using Autopilot.Core.Pool;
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
        var noPool = new Option<bool>("--no-pool") { Description = "Leave the pool and the parked list as they are. Without it a task that was in the pool or parked (or comes back agent-ready) is put back in the pool, and the tasks parked only because they waited on it are unparked." };
        var command = new Command("answer", "Answer the triage question of a task by option number, then triage it again with the answer. The answer is stored in Autopilot (as 'task comment' does); a tracker is written to only with --post.") { id, option, note, post, noTriage, noPool };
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

            var stored = await new TriageStore(target.RepoRoot, target.DataFolder).LoadAsync(itemId, ct).ConfigureAwait(false);
            string answer;
            if (pick is { } n)
            {
                var question = TriageQuestion.Resolve(stored?.Reason ?? string.Empty, stored?.Options, stored?.Recommended);
                try { answer = TriageAnswer.Compose(question.Options, n, extra); }
                catch (ArgumentException ex) { throw new UsageException(ex.Message); }
            }
            else
            {
                answer = extra!.Trim();
            }

            // ADR 0275: this command cannot prove that a person typed the answer, so it may only decline a site, never trust one.
            if (stored is { Label: TriageLabel.NeedsHuman } && LinkTrust.HostOf(stored.Topic, stored.Reason) is { } host)
            {
                if (!(pick == LinkTrust.NoOption || (pick is null && LinkTrust.IsDecline(answer, stored))))
                {
                    throw new UsageException($"Task {number} asks whether to trust {host}, and this command cannot answer yes. {LinkTrust.WhereToTrust} "
                        + $"To go on without the link: --option {LinkTrust.NoOption}. Nothing was recorded.");
                }

                new TrustedSiteStore(workspace, project.Key).Decline(itemId, host);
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

            var keepOut = parse.GetValue(noPool);
            var state = new PoolStateStore(workspace, project.Key);
            var pool = new PoolService(workspace, project.Key);
            var wasIn = pool.List().Any(p => p.WorkItemId == itemId) || state.Parked().Any(p => p.WorkItemId == itemId);

            if (parse.GetValue(noTriage))
            {
                await context.Out.WriteLineAsync($"Triage was not run. Run: autopilot triage {itemId}{(tracker ? " --record local" : string.Empty)}").ConfigureAwait(false);
                if (!keepOut && wasIn)
                {
                    await PutBackAsync(state, pool, itemId, context).ConfigureAwait(false);
                }

                return exit;
            }

            var triaged = await PipelineCommands.TriageInProcessAsync(target, itemId, tracker, null, context, ct).ConfigureAwait(false);
            if (!keepOut)
            {
                var ready = (await new TriageStore(target.RepoRoot, target.DataFolder).LoadAsync(itemId, ct).ConfigureAwait(false))?.Label == TriageLabel.AgentReady;
                if (wasIn || ready)
                {
                    await PutBackAsync(state, pool, itemId, context).ConfigureAwait(false);
                }
            }

            return exit != ExitCodes.Ok ? exit : triaged;
        });
        return command;
    }

    /// <summary>
    /// Puts the answered task back in the pool like the UI's Save and continue, and the tasks parked only because they waited
    /// on it (directly or behind another such dependent). A task already queued is not added again.
    /// </summary>
    private static async Task PutBackAsync(PoolStateStore state, PoolService pool, string itemId, CliContext context)
    {
        var back = new List<string> { itemId };
        var seen = new HashSet<string>(back, StringComparer.Ordinal);
        var parked = state.Parked();
        for (var i = 0; i < back.Count; i++)
        {
            foreach (var p in parked)
            {
                if (ParkCodes.CodeOf(p) == ParkCode.DependencyParked && ParkCodes.DependencyOf(p.Reason) is { } root
                    && string.Equals(root, back[i], StringComparison.Ordinal) && seen.Add(p.WorkItemId))
                {
                    back.Add(p.WorkItemId);
                }
            }
        }

        foreach (var id in back)
        {
            state.Unpark(id);
            pool.Add(id);
            await context.Out.WriteLineAsync($"Task {id} is back in the pool.").ConfigureAwait(false);
        }
    }
}
