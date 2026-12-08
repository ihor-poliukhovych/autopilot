using System.CommandLine;
using Autopilot.Core.Local;
using Autopilot.Core.Tasks;

namespace Autopilot.Cli.Commands;

/// <summary>
/// <c>inbox dismiss|restore|retriage</c> (#826): the Inbox actions of the web page for a question. A dismissal is kept in the
/// workspace database, never in the tracker, and hides the question of the current triage only: a later triage that
/// asks a new question shows it again.
/// </summary>
public static class InboxCommand
{
    public static Command Create(ProjectOptions projectOption, CliContext context)
    {
        var kind = new Argument<string>("kind") { Description = "The kind of the Inbox item. Only question is supported here." };
        var id = new Argument<string>("id") { Description = "The id of the work item." };
        var dismiss = new Command("dismiss", "Hide the current question of a work item from the Inbox, for a tracker or a local-task project. Nothing is written to the tracker. A later triage with a new question shows it again.") { kind, id };
        dismiss.SetAction(async (parse, ct) =>
        {
            RequireQuestion(parse.GetRequiredValue(kind));
            var itemId = parse.GetRequiredValue(id);
            var target = projectOption.Resolve(parse);
            var (project, workspace) = target.RequireRegistered();
            var triage = new TriageStore(target.RepoRoot, target.DataFolder);
            var at = await QuestionDismissals.CurrentQuestionTimeAsync(triage, target.LocalTasks, itemId, ct).ConfigureAwait(false)
                ?? throw new UsageException($"Work item {itemId} has no question to dismiss.");
            var who = LocalTaskService.DefaultAuthor();
            new QuestionDismissals(workspace, project.Key).Dismiss(itemId, at, who, DateTimeOffset.UtcNow, target.LocalTasks);
            await context.Out.WriteLineAsync($"Dismissed the question of {itemId} by {who}.").ConfigureAwait(false);
            return ExitCodes.Ok;
        });

        var restoreKind = new Argument<string>("kind") { Description = "The kind of the Inbox item. Only question is supported here." };
        var restoreId = new Argument<string>("id") { Description = "The id of the work item." };
        var restore = new Command("restore", "Show the dismissed questions of a work item in the Inbox again.") { restoreKind, restoreId };
        restore.SetAction((parse, _) =>
        {
            RequireQuestion(parse.GetRequiredValue(restoreKind));
            var itemId = parse.GetRequiredValue(restoreId);
            var (project, workspace) = projectOption.Resolve(parse).RequireRegistered();
            var restored = new QuestionDismissals(workspace, project.Key).Restore(itemId);
            return context.Out.WriteLineAsync(restored ? $"Restored the question of {itemId}." : $"Work item {itemId} had no dismissed question.")
                .ContinueWith(_ => ExitCodes.Ok, TaskScheduler.Default);
        });

        var retriageId = new Argument<string>("id") { Description = "The id of the work item." };
        var retriage = new Command("retriage", "Triage a work item again: the new result replaces its question, or the item leaves the Inbox when it becomes agent-ready. The same as autopilot triage <id>.") { retriageId };
        retriage.SetAction(async (parse, ct) =>
        {
            var target = projectOption.Resolve(parse);
            return await PipelineCommands.WithPipelineAsync(target, null, context, ct, async pipeline =>
            {
                var results = await pipeline.TriageAsync(parse.GetRequiredValue(retriageId), ct).ConfigureAwait(false);
                await PipelineCommands.PrintTriageAsync(context.Out, results).ConfigureAwait(false);
                return results.Any(r => !r.Succeeded) ? ExitCodes.Failure : ExitCodes.Ok;
            }, onIntegrationBranch: true).ConfigureAwait(false);
        });

        return new Command("inbox", "Act on Inbox questions: dismiss, restore, retriage.") { dismiss, restore, retriage };
    }

    private static void RequireQuestion(string kind)
    {
        if (!string.Equals(kind, "question", StringComparison.Ordinal))
        {
            throw new UsageException("Only a question can be dismissed or restored here; use the web Inbox for other kinds.");
        }
    }
}
