using System.CommandLine;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Jobs;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;
using Autopilot.Core.Triage;

namespace Autopilot.Cli.Commands;

/// <summary>
/// <c>inbox dismiss|restore|retriage</c>: the Inbox actions of the web page for a question. A dismissal is kept in the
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
            new QuestionDismissals(workspace, project.Key).Dismiss(itemId, at, who, TimeProvider.System.GetUtcNow(), target.LocalTasks);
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

        var staleJob = new Option<string?>("--job") { Description = "Used by the web UI and the pool: the job this process reports to.", Hidden = true };
        var staleMax = new Option<int?>("--max") { Description = "At most this many items. Default: triage.autoRetriageMax of the project." };
        var retriageStale = new Command("retriage-stale", "Triage again, one at a time, the needs-human items whose triage is stale because the triage rules changed. At most triage.autoRetriageMax items and within the daily agent-run budget; the rest stay stale.") { staleJob, staleMax };
        retriageStale.SetAction((parse, ct) => RetriageStaleAsync(projectOption.Resolve(parse), parse.GetValue(staleJob), parse.GetValue(staleMax), context, ct));

        return new Command("inbox", "Act on Inbox questions: dismiss, restore, retriage, retriage-stale.") { dismiss, restore, retriage, retriageStale };
    }

    /// <summary>The automatic re-triage of stale needs-human items, as a job when <paramref name="jobId"/> is given (the job list shows it).</summary>
    private static async Task<int> RetriageStaleAsync(ProjectTarget target, string? jobId, int? max, CliContext context, CancellationToken ct)
    {
        var (project, workspace) = target.RequireRegistered();
        var jobs = new JobService(workspace, project.Key, context.IsProcessAlive);
        var job = jobId is null ? null : jobs.Get(jobId) ?? throw new UsageException($"There is no job \"{jobId}\" in project {project.Key}.");
        using var log = job is null ? null : new JobLogWriter(job.LogPath, step => jobs.SetStep(job.Id, step));
        var jobContext = log is null ? context : context with { Out = log, Error = log };
        if (job is not null)
        {
            jobs.MarkRunning(job.Id, Environment.ProcessId);
        }

        try
        {
            var config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
            var items = ProjectServices.CreateModules(target.RepoRoot, config, target.DataFolder, target.LocalTasks).WorkItems;
            var exit = await PipelineCommands.WithPipelineAsync(target, null, jobContext, ct, async pipeline =>
            {
                var entries = await new WorkItemListService(items, new TriageStore(target.RepoRoot, target.DataFolder), new PoolService(workspace, project.Key), new Autopilot.Core.Runs.RunStore(workspace, project.Key))
                    .ListAsync(ct).ConfigureAwait(false);
                var ids = StaleTriageRetrier.StaleQuestionIds(entries);
                var budget = new PoolAgentRunBudget(new PoolStateStore(workspace, project.Key), config.Pool.Budget.MaxAgentRuns, TimeProvider.System, "retriage");
                // An item stopped by the usage limit is parked until the reset and triaged again; it is not counted as failed.
                var result = await StaleTriageRetrier.RunAsync(ids, max ?? config.Triage.AutoRetriageMax, budget, async (id, token) =>
                {
                    var results = await pipeline.TriageAsync(id, token).ConfigureAwait(false);
                    await PipelineCommands.PrintTriageAsync(jobContext.Out, results).ConfigureAwait(false);
                    return (IReadOnlyList<string>)[.. results.Where(r => !r.Succeeded).Select(r => r.Error ?? string.Empty)];
                }, (id, text) =>
                {
                    if (job is not null) { jobs.SetStep(job.Id, text); }
                    jobContext.Out.WriteLine($"{text}. The job waits and triages #{id} again then.");
                }, context.UsageLimitDelay ?? (wait => Task.Delay(wait, ct)), context.Clock ?? TimeProvider.System, TimeZoneInfo.Local, ct).ConfigureAwait(false);
                var summary = $"Re-triaged {result.Retriaged} of {ids.Count} stale question(s); {result.Failed} failed, {result.Left} left for the manual Re-triage."
                    + (result.StoppedBecause is { } why ? " Stopped: " + why : string.Empty);
                await jobContext.Out.WriteLineAsync(summary).ConfigureAwait(false);
                if (job is not null)
                {
                    jobs.Finish(job.Id, result.Failed == 0 ? JobStatus.Succeeded : JobStatus.Failed, summary);
                }

                return result.Failed == 0 ? ExitCodes.Ok : ExitCodes.Failure;
            }, onIntegrationBranch: true).ConfigureAwait(false);
            if (job is not null)
            {
                // Finish does nothing for a job that already ended, so this only marks a run that never got that far.
                jobs.Finish(job.Id, JobStatus.Failed, "The re-triage could not start; see the log.");
            }

            return exit;
        }
        catch (OperationCanceledException)
        {
            if (job is not null) { jobs.Finish(job.Id, JobStatus.Cancelled, "Cancelled."); }
            throw;
        }
        catch (Exception ex) when (job is not null && ex is not UsageException)
        {
            await jobContext.Error.WriteLineAsync($"Error: {ex.Message}").ConfigureAwait(false);
            jobs.Finish(job.Id, JobStatus.Failed, ex.Message);
            return ExitCodes.Failure;
        }
    }

    /// <summary>
    /// The pool's look at the triage rules: the first time this workspace sees a new triage prompt version for the
    /// project, one job re-triages its stale needs-human items. Never stops the pool: a problem here is only not starting.
    /// </summary>
    internal static async Task QueueAutoRetriageAsync(ProjectTarget target, AutopilotConfig config, IWorkItemSource items, CliContext context, CancellationToken ct)
    {
        try
        {
            if (target.Project is not { } project || target.Workspace is not { } workspace)
            {
                return;
            }

            var trigger = new AutoRetriageTrigger(new Autopilot.Core.Workspace.WorkspaceSettings(workspace), project.Key);
            var list = new WorkItemListService(items, new TriageStore(target.RepoRoot, target.DataFolder), new PoolService(workspace, project.Key), new Autopilot.Core.Runs.RunStore(workspace, project.Key));
            if (!await trigger.TakeAsync(config.Triage, list.ListAsync, ct).ConfigureAwait(false))
            {
                return;
            }

            var (file, leading) = ProgramLocation.Current(context);
            var job = new JobService(workspace, project.Key, context.IsProcessAlive).Start(
                "stale", context.JobLauncher ?? new DetachedProcessLauncher(), file,
                jobId => [.. leading, "inbox", "retriage-stale", "--job", jobId, "--project", project.Key, "--workspace", workspace.Root],
                Autopilot.Core.Scheduling.JobDefaults.WorkingDirectory(workspace), JobKinds.RetriageStale);
            await context.Out.WriteLineAsync($"The triage rules changed: job {job.Id} triages the stale questions again.").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await context.Error.WriteLineAsync($"Automatic re-triage not started: {ex.Message}").ConfigureAwait(false);
        }
    }

    private static void RequireQuestion(string kind)
    {
        if (!string.Equals(kind, "question", StringComparison.Ordinal))
        {
            throw new UsageException("Only a question can be dismissed or restored here; use the web Inbox for other kinds.");
        }
    }
}
