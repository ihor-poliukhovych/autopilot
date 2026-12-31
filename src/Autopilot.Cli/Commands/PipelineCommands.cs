using System.CommandLine;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Jobs;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Pipeline;

namespace Autopilot.Cli.Commands;

/// <summary><c>triage [id]</c>, <c>implement &lt;id&gt;</c> and <c>run [--limit N]</c>.</summary>
public static class PipelineCommands
{
    /// <summary>The one value of <c>triage --record</c>.</summary>
    internal const string RecordLocal = "local";

    public static Command CreateTriage(ProjectOptions projectOption, CliContext context)
    {
        var id = new Argument<string?>("id") { Description = "One work item id. Default: every open item.", Arity = ArgumentArity.ZeroOrOne };
        var source = SourceOption();
        var job = new Option<string?>("--job") { Description = "Used by the web UI: the job this process reports to.", Hidden = true };
        var record = new Option<string?>("--record") { Description = "Only 'local': triage again with the local answer and store the result in Autopilot only. No tag, comment or event is written to the tracker for this run; the setting recordTriage does not change." };
        record.AcceptOnlyFromAmong(RecordLocal);
        var flags = new ModelFlags();
        var command = new Command("triage", "Sort work items into agent-ready and needs-human.") { id, source, job, record };
        flags.AddTo(command);
        command.SetAction(async (parse, ct) =>
        {
            var ctx = flags.Apply(parse, context);
            var target = projectOption.Resolve(parse);
            var triageId = parse.GetValue(id) is { } given ? ResolveItemId(target, given, parse.GetValue(source)) : null;
            if (parse.GetValue(job) is { } jobId)
            {
                return await TriageAsJobAsync(target, triageId, jobId, parse.GetValue(source), ctx, ct, string.Equals(parse.GetValue(record), RecordLocal, StringComparison.Ordinal)).ConfigureAwait(false);
            }

            return await TriageInProcessAsync(target, triageId, string.Equals(parse.GetValue(record), RecordLocal, StringComparison.Ordinal), parse.GetValue(source), ctx, ct).ConfigureAwait(false);
        });
        return command;
    }

    /// <summary>Triages one item (or all) in this process. <paramref name="local"/> writes nothing to the tracker (ADR 0184).</summary>
    internal static async Task<int> TriageInProcessAsync(ProjectTarget target, string? itemId, bool local, string? source, CliContext ctx, CancellationToken ct)
    {
        if (local)
        {
            await ctx.Out.WriteLineAsync("--record local: the result is stored in Autopilot only; nothing is written to the tracker.").ConfigureAwait(false);
        }

        return await WithPipelineAsync(target, source, ctx, ct, async pipeline =>
        {
            var results = await pipeline.TriageAsync(itemId, ct).ConfigureAwait(false);
            await PrintTriageAsync(ctx.Out, results, local).ConfigureAwait(false);
            return results.Any(r => !r.Succeeded) ? ExitCodes.Failure : ExitCodes.Ok;
        }, onIntegrationBranch: true, wrapItems: local ? new Func<IWorkItemSource, IWorkItemSource>(items => new Autopilot.Core.Tasks.LocalTriageRecordingSource(items)) : null).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>investigate &lt;id&gt;</c> (ADR 0133): a read-only agent investigates a task that is a question and writes a report; the
    /// outcome is a decision for a person, a close, or an agent-ready task. Prints the report. Runs again on request, also for a
    /// task triage did not call a question.
    /// </summary>
    public static Command CreateInvestigate(ProjectOptions projectOption, CliContext context)
    {
        var id = new Argument<string>("id") { Description = "Work item id of the question to investigate." };
        var source = SourceOption();
        var job = new Option<string?>("--job") { Description = "Used by the web UI: the job this process reports to.", Hidden = true };
        var flags = new ModelFlags();
        var command = new Command("investigate", "Investigate a task that is a question: a read-only agent reads the code, the git history and the allowed tools, and writes a report. Exit code 0 when the report was written.") { id, source, job };
        flags.AddTo(command);
        command.SetAction(async (parse, ct) =>
        {
            var ctx = flags.Apply(parse, context);
            var target = projectOption.Resolve(parse);
            var itemId = ResolveItemId(target, parse.GetRequiredValue(id), parse.GetValue(source));
            if (parse.GetValue(job) is { } jobId)
            {
                return await InvestigateAsJobAsync(target, itemId, jobId, parse.GetValue(source), ctx, ct).ConfigureAwait(false);
            }

            return await WithPipelineAsync(target, parse.GetValue(source), ctx, ct, async pipeline =>
            {
                var result = await pipeline.InvestigateAsync(itemId, ct).ConfigureAwait(false);
                await PrintInvestigationAsync(ctx.Out, result).ConfigureAwait(false);
                return result.Succeeded ? ExitCodes.Ok : ExitCodes.Failure;
            }, onIntegrationBranch: true).ConfigureAwait(false);
        });
        return command;
    }

    private static async Task<int> InvestigateAsJobAsync(ProjectTarget target, string itemId, string jobId, string? source, CliContext context, CancellationToken ct)
    {
        var (project, workspace) = target.RequireRegistered();
        var jobs = new JobService(workspace, project.Key, context.IsProcessAlive);
        var job = jobs.Get(jobId) ?? throw new UsageException($"There is no job \"{jobId}\" in project {project.Key}.");
        using var log = new JobLogWriter(job.LogPath, step => jobs.SetStep(jobId, step));
        var jobContext = context with { Out = log, Error = log };
        jobs.MarkRunning(jobId, Environment.ProcessId);
        try
        {
            var exit = await WithPipelineAsync(target, source, jobContext, ct, async pipeline =>
            {
                var result = await pipeline.InvestigateAsync(itemId, ct).ConfigureAwait(false);
                await PrintInvestigationAsync(log, result).ConfigureAwait(false);
                jobs.Finish(jobId, result.Succeeded ? JobStatus.Succeeded : JobStatus.Failed, result.Succeeded ? "Investigation done." : result.Error ?? "The investigation failed.");
                return result.Succeeded ? ExitCodes.Ok : ExitCodes.Failure;
            }, onIntegrationBranch: true).ConfigureAwait(false);

            jobs.Finish(jobId, JobStatus.Failed, "The investigation could not start; see the log.");
            return exit;
        }
        catch (OperationCanceledException)
        {
            jobs.Finish(jobId, JobStatus.Cancelled, "Cancelled.");
            throw;
        }
        catch (Exception ex)
        {
            await log.WriteLineAsync($"Error: {ex.Message}").ConfigureAwait(false);
            jobs.Finish(jobId, JobStatus.Failed, ex.Message);
            return ExitCodes.Failure;
        }
    }

    internal static async Task PrintInvestigationAsync(TextWriter output, InvestigateItemResult result)
    {
        if (result.Report is null || result.Triage is null)
        {
            await output.WriteLineAsync($"  {result.WorkItemId}  ERROR        {result.Title}").ConfigureAwait(false);
            await output.WriteLineAsync($"        {result.Error}").ConfigureAwait(false);
            return;
        }

        await output.WriteLineAsync().ConfigureAwait(false);
        await output.WriteLineAsync($"Investigation of {result.WorkItemId}: {result.Title}").ConfigureAwait(false);
        await output.WriteLineAsync().ConfigureAwait(false);
        await output.WriteLineAsync(result.Report.ToMarkdown()).ConfigureAwait(false);
        await output.WriteLineAsync($"Now {TriageStore.Label(result.Triage.Label)}. Report in the task's run folder (investigation.md).").ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the triage the web UI started: the job row says running, then succeeded or failed with the error
    /// text, so the page that started it can show what happened.
    /// </summary>
    private static async Task<int> TriageAsJobAsync(ProjectTarget target, string? itemId, string jobId, string? source, CliContext context, CancellationToken ct, bool local = false)
    {
        var (project, workspace) = target.RequireRegistered();
        var jobs = new JobService(workspace, project.Key, context.IsProcessAlive);
        var job = jobs.Get(jobId) ?? throw new UsageException($"There is no job \"{jobId}\" in project {project.Key}.");
        using var log = new JobLogWriter(job.LogPath, step => jobs.SetStep(jobId, step));
        var jobContext = context with { Out = log, Error = log };
        jobs.MarkRunning(jobId, Environment.ProcessId);
        try
        {
            var exit = await WithPipelineAsync(target, source, jobContext, ct, async pipeline =>
            {
                // A usage limit parks the job until the reset and runs the triage again; it does not fail the job.
                IReadOnlyList<TriageItemResult> results = [];
                await UsageLimitParking.RunAsync(async () =>
                {
                    results = await pipeline.TriageAsync(itemId, ct).ConfigureAwait(false);
                    await PrintTriageAsync(log, results, local).ConfigureAwait(false);
                    return results.Where(r => !r.Succeeded).Select(r => r.Error ?? string.Empty).ToList();
                }, text =>
                {
                    jobs.SetStep(jobId, text);
                    log.WriteLine($"{text}. The job waits and runs the triage again then.");
                }, context.UsageLimitDelay ?? (wait => Task.Delay(wait, ct)), context.Clock ?? TimeProvider.System, TimeZoneInfo.Local).ConfigureAwait(false);
                var errors = results.Where(r => !r.Succeeded).Select(r => r.Error).ToList();
                if (itemId is not null && errors.Count > 0 && errors.All(e => e is not null && e.Contains(LockHeldText, StringComparison.Ordinal)))
                {
                    // Another process triages this task right now: wait for it instead of failing on its lock.
                    return await JoinRunningTriageAsync(new TaskRunLock(workspace, context.IsProcessAlive), jobs, jobId, project.Key, itemId, log, context.JoinPollInterval ?? TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                }

                jobs.Finish(jobId, errors.Count == 0 ? JobStatus.Succeeded : JobStatus.Failed, errors.Count == 0 ? "Triage done." : string.Join(' ', errors));
                return errors.Count == 0 ? ExitCodes.Ok : ExitCodes.Failure;
            }, onIntegrationBranch: true, wrapItems: local ? new Func<IWorkItemSource, IWorkItemSource>(items => new Autopilot.Core.Tasks.LocalTriageRecordingSource(items)) : null).ConfigureAwait(false);

            // Finish does nothing for a job that already ended, so this only marks a triage that never got that far.
            jobs.Finish(jobId, JobStatus.Failed, "The triage could not start; see the log.");
            return exit;
        }
        catch (OperationCanceledException)
        {
            jobs.Finish(jobId, JobStatus.Cancelled, "Cancelled.");
            throw;
        }
        catch (Exception ex)
        {
            await log.WriteLineAsync($"Error: {ex.Message}").ConfigureAwait(false);
            jobs.Finish(jobId, JobStatus.Failed, ex.Message);
            return ExitCodes.Failure;
        }
    }

    private const string LockHeldText = "already being worked on";

    /// <summary>
    /// The task's triage is run by another process: waits until it ends and finishes the job Succeeded without
    /// triaging again. Fails plainly when the other triage outlasts the triage timeout.
    /// </summary>
    private static async Task<int> JoinRunningTriageAsync(TaskRunLock locks, JobService jobs, string jobId, string projectKey, string itemId, TextWriter log, TimeSpan poll, CancellationToken ct)
    {
        var timeout = TimeSpan.FromMinutes(RoleConfig.DefaultTimeoutMinutes(AgentRole.Triage));
        var started = TimeProvider.System.GetUtcNow();
        var first = locks.TriageHolder(projectKey, itemId);
        var pid = first?.Pid;
        while (locks.TriageHolder(projectKey, itemId) is { } holder)
        {
            pid = holder.Pid;
            jobs.SetStep(jobId, $"Waiting for the triage already running (process {holder.Pid})");
            if (TimeProvider.System.GetUtcNow() - started > timeout)
            {
                var message = $"The other triage of #{itemId} did not end in time.";
                await log.WriteLineAsync(message).ConfigureAwait(false);
                jobs.Finish(jobId, JobStatus.Failed, message);
                return ExitCodes.Failure;
            }

            await Task.Delay(poll, ct).ConfigureAwait(false);
        }

        var done = pid is { } p
            ? $"Joined the triage that was already running (process {p})."
            : "Joined the triage that was already running.";
        await log.WriteLineAsync(done).ConfigureAwait(false);
        jobs.Finish(jobId, JobStatus.Succeeded, done);
        return ExitCodes.Ok;
    }

    public static Command CreateImplement(ProjectOptions projectOption, CliContext context)
    {
        var id = new Argument<string>("id") { Description = "Work item id; triage must have marked it agent-ready." };
        var source = SourceOption();
        var noPublish = NoPublishOption();
        var detach = new Option<bool>("--detach") { Description = "Start the run in the background and print the job id (see 'autopilot job')." };
        var job = new Option<string?>("--job") { Description = "Used by --detach: the job this process reports to.", Hidden = true };
        var reworkFile = new Option<string?>("--rework-file") { Description = "A rework: continue on the task's existing branch with the text of this file (review comments, each prefixed with file:line) as the instruction.", Hidden = true };
        var command = new Command("implement", "Implement one agent-ready item: worktree, implementer, reviewer, merge gate, draft. Exit code 0 only when a draft was published.") { id, source, noPublish, detach, job, reworkFile };
        var flags = new ModelFlags();
        flags.AddTo(command);
        command.SetAction(async (parse, ct) =>
        {
            var ctx = flags.Apply(parse, context);
            var target = projectOption.Resolve(parse);
            var itemId = ResolveItemId(target, parse.GetRequiredValue(id), parse.GetValue(source));
            var rework = ReadReworkFile(parse.GetValue(reworkFile));
            if (parse.GetValue(detach))
            {
                return await StartDetachedAsync(target, itemId, ctx, parse.GetValue(source), parse.GetValue(noPublish)).ConfigureAwait(false);
            }

            if (parse.GetValue(job) is { } jobId)
            {
                return await RunAsJobAsync(target, itemId, jobId, parse.GetValue(source), ctx, ct, rework, parse.GetValue(noPublish)).ConfigureAwait(false);
            }

            return await WithPipelineAsync(target, parse.GetValue(source), ctx, ct, async pipeline =>
            {
                var result = await RecordedAsync(target, ctx, null, () => pipeline.ImplementAsync(itemId, ct, rework)).ConfigureAwait(false);
                await PrintImplementAsync(ctx.Out, result).ConfigureAwait(false);
                return result.Outcome == ImplementOutcome.Published ? ExitCodes.Ok : ExitCodes.Failure;
            }, releaseOfItem: itemId, noPublish: parse.GetValue(noPublish), announceDraft: true).ConfigureAwait(false);
        });
        return command;
    }

    /// <summary>
    /// The work item id the pipeline takes for the id a person typed. On a tracker project the id is a tracker id (kept as
    /// it is when a local copy has it) or an Autopilot task number, which becomes the tracker id the copy stores. A local
    /// project, or a run with <c>--source local</c> (which reads tasks by number), passes the id through unchanged.
    /// </summary>
    public static string ResolveItemId(ProjectTarget target, string given, string? source = null)
    {
        if (string.Equals(source, ProjectServices.LocalSource, StringComparison.OrdinalIgnoreCase) || target.Project is not { } project || target.Workspace is not { } workspace || project.TaskSource == Autopilot.Core.Workspace.ProjectRegistry.LocalSource)
        {
            return given;
        }

        var tasks = new Autopilot.Core.Tasks.LocalTaskService(workspace, project.Key);
        if (tasks.FindByExternalId(given) is not null)
        {
            return given;
        }

        if (Autopilot.Core.Tasks.LocalTaskService.TryParseNumber(given, out var number) && tasks.Get(number) is { } task)
        {
            return task.ExternalId ?? throw new UsageException($"Task {number} in project {project.Key} has no tracker id, so it cannot be used here. Give the tracker id of the item.");
        }

        throw new UsageException($"Work item {given} was not found in project {project.Key}. Give a tracker id or an Autopilot task number.");
    }

    /// <summary>The instruction text of --rework-file; null without the option. A missing or empty file is a usage error.</summary>
    internal static string? ReadReworkFile(string? path)
    {
        if (path is null)
        {
            return null;
        }

        if (!File.Exists(path))
        {
            throw new UsageException($"The rework file {path} does not exist.");
        }

        var text = File.ReadAllText(path);
        return string.IsNullOrWhiteSpace(text) ? throw new UsageException($"The rework file {path} is empty.") : text;
    }

    /// <summary>Runs one implement under the project's run lock and records the run, when the project is registered.</summary>
    private static async Task<ImplementResult> RecordedAsync(ProjectTarget target, CliContext context, string? jobId, Func<Task<ImplementResult>> implement)
    {
        if (target.Project is null || target.Workspace is null)
        {
            return await implement().ConfigureAwait(false);
        }

        using var held = new ProjectRunLock(target.Workspace, context.IsProcessAlive).Acquire(target.Project.Key, jobId is null ? "implement" : $"job {jobId}");
        var started = TimeProvider.System.GetUtcNow();
        var result = await implement().ConfigureAwait(false);
        new RunStore(target.Workspace, target.Project.Key).Record(result, started, jobId, ModelFlags.ResolveImplementer(target, context, result.WorkItemId));
        ParkHeldAssertions(target, result, context.Error);
        return result;
    }

    /// <summary>
    /// A change the gate holds for a person's approval of changed assertions (ADR 0203) is parked whichever command ran it, so the
    /// Inbox card and <c>pool approve-assertions</c> work. Any other rejection is not parked here,
    /// and neither is a hold whose changes were not stored: nobody could approve it, so an error says that instead.
    /// </summary>
    internal static void ParkHeldAssertions(ProjectTarget target, ImplementResult result, TextWriter error)
    {
        if (target.Project is not { } project || target.Workspace is not { } workspace
            || result is not { Outcome: ImplementOutcome.Rejected, AssertionChangeReason: { } reason })
        {
            return;
        }

        if (new Autopilot.Core.Gate.AssertionApprovalStore(workspace.ProjectFolder(project.Key)).Pending(result.WorkItemId) is null)
        {
            error.WriteLine($"{result.WorkItemId}: the changed assertions the gate held were not stored, so they cannot be approved and the task is not parked: there is nothing for 'approve-assertions' or the Inbox. Run the task again.");
            return;
        }

        new Autopilot.Core.Pool.PoolStateStore(workspace, project.Key).Park(result.WorkItemId, null, reason, TimeProvider.System.GetUtcNow(), Autopilot.Core.Pool.ParkCode.AssertionChanges);
    }

    private static async Task<int> StartDetachedAsync(ProjectTarget target, string itemId, CliContext context, string? source, bool noPublish)
    {
        var (project, workspace) = target.RequireRegistered();
        if (!ProjectPaths.IsValidId(itemId))
        {
            throw new UsageException(ProjectPaths.InvalidIdMessage(itemId));
        }

        var (file, leading) = ProgramLocation.Current(context);
        var job = new JobService(workspace, project.Key, context.IsProcessAlive).Start(
            itemId,
            context.JobLauncher ?? new DetachedProcessLauncher(),
            file,
            jobId => [.. leading, "implement", itemId, "--job", jobId, "--project", project.Key, "--workspace", workspace.Root, .. DraftArguments(source, noPublish), .. ModelFlags.ToArguments(context.ModelSelection)],
            Autopilot.Core.Scheduling.JobDefaults.WorkingDirectory(workspace));
        await context.Out.WriteLineAsync($"Started job {job.Id} for {itemId}. Follow it with 'autopilot job show {job.Id} --log --project {project.Key}'.").ConfigureAwait(false);
        return ExitCodes.Ok;
    }

    /// <summary>The options of the foreground run that the background job must repeat, so it reads and publishes the same way.</summary>
    internal static IEnumerable<string> DraftArguments(string? source, bool noPublish)
    {
        if (source is not null)
        {
            yield return "--source";
            yield return source;
        }

        if (noPublish)
        {
            yield return "--no-publish";
        }
    }

    private static async Task<int> RunAsJobAsync(ProjectTarget target, string itemId, string jobId, string? source, CliContext context, CancellationToken ct, string? rework = null, bool noPublish = false)
    {
        var (project, workspace) = target.RequireRegistered();
        var jobs = new JobService(workspace, project.Key, context.IsProcessAlive);
        var job = jobs.Get(jobId) ?? throw new UsageException($"There is no job \"{jobId}\" in project {project.Key}.");
        using var log = new JobLogWriter(job.LogPath, step => jobs.SetStep(jobId, step));
        var jobContext = context with { Out = log, Error = log };
        jobs.MarkRunning(jobId, Environment.ProcessId);
        try
        {
            var exit = await WithPipelineAsync(target, source, jobContext, ct, async pipeline =>
            {
                // A usage limit parks the job until the reset and runs the implement again; it does not fail the job.
                var result = await UsageLimitParking.RunImplementAsync(async () =>
                {
                    var run = await RecordedAsync(target, jobContext, jobId, () => pipeline.ImplementAsync(itemId, ct, rework)).ConfigureAwait(false);
                    await PrintImplementAsync(log, run).ConfigureAwait(false);
                    return run;
                }, text =>
                {
                    jobs.SetStep(jobId, text);
                    log.WriteLine($"{text}. The job waits and runs the implement again then.");
                }, context.UsageLimitDelay ?? (wait => Task.Delay(wait, ct)), context.Clock ?? TimeProvider.System, TimeZoneInfo.Local).ConfigureAwait(false);
                jobs.Finish(jobId, result.Outcome == ImplementOutcome.Published ? JobStatus.Succeeded : JobStatus.Failed, result.Message);
                return result.Outcome == ImplementOutcome.Published ? ExitCodes.Ok : ExitCodes.Failure;
            }, releaseOfItem: itemId, noPublish: noPublish, announceDraft: true).ConfigureAwait(false);

            // Finish does nothing for a job that already ended, so this only marks a run that never got that far.
            jobs.Finish(jobId, JobStatus.Failed, "The job could not start; see the log.");
            return exit;
        }
        catch (OperationCanceledException)
        {
            jobs.Finish(jobId, JobStatus.Cancelled, "Cancelled.");
            throw;
        }
        catch (Exception ex)
        {
            await log.WriteLineAsync($"Error: {ex.Message}").ConfigureAwait(false);
            jobs.Finish(jobId, JobStatus.Failed, ex.Message);
            return ExitCodes.Failure;
        }
    }

    public static Command CreateRun(ProjectOptions projectOption, CliContext context)
    {
        var limit = new Option<int?>("--limit") { Description = "Implement at most this many items." };
        var source = SourceOption();
        var command = new Command("run", "Triage every open item, then implement the agent-ready ones. Exit code 1 when something broke.") { limit, source };
        var flags = new ModelFlags();
        flags.AddTo(command);
        command.SetAction((parse, ct) =>
        {
            var ctx = flags.Apply(parse, context);
            var max = parse.GetValue(limit);
            if (max is <= 0)
            {
                throw new UsageException("--limit must be greater than 0.");
            }

            var target = projectOption.Resolve(parse);
            return WithPipelineAsync(target, parse.GetValue(source), ctx, ct, async pipeline =>
            {
                var started = TimeProvider.System.GetUtcNow();
                var summary = await pipeline.RunAsync(max, ct).ConfigureAwait(false);
                if (target.Project is not null && target.Workspace is not null)
                {
                    var store = new RunStore(target.Workspace, target.Project.Key);
                    foreach (var implemented in summary.Implemented)
                    {
                        store.Record(implemented, started, null, ModelFlags.ResolveImplementer(target, ctx, implemented.WorkItemId));
                        ParkHeldAssertions(target, implemented, context.Error);
                    }
                }

                await PrintTriageAsync(ctx.Out, summary.Triage).ConfigureAwait(false);
                foreach (var result in summary.Implemented)
                {
                    await ctx.Out.WriteLineAsync().ConfigureAwait(false);
                    await PrintImplementAsync(ctx.Out, result).ConfigureAwait(false);
                }

                foreach (var skipped in summary.Skipped)
                {
                    await ctx.Out.WriteLineAsync($"Skipped {skipped}").ConfigureAwait(false);
                }

                var broke = summary.Triage.Any(t => !t.Succeeded) || summary.Implemented.Any(i => i.Outcome == ImplementOutcome.Failed);
                return broke ? ExitCodes.Failure : ExitCodes.Ok;
            }, buildsOnBaseBranch: true);
        });
        return command;
    }

    /// <summary><c>--source local</c>: read <c>.autopilot/tasks/</c> for this run, whatever modules.workItems says.</summary>
    private static Option<string?> SourceOption()
    {
        var option = new Option<string?>("--source")
        {
            Description = "Where work items come from for this run. 'local' reads .autopilot/tasks/ (and keeps drafts local) even when modules.workItems is remote.",
        };
        option.AcceptOnlyFromAmong(ProjectServices.LocalSource);
        return option;
    }

    /// <summary><c>--no-publish</c>: keep the draft local whatever modules.publisher says; the work items still come from where the settings or --source say.</summary>
    private static Option<bool> NoPublishOption() =>
        new("--no-publish") { Description = "Keep the draft local (no pull request) even when modules.publisher is a tracker. Unlike --source local, the work item is still read from where the settings say." };

    /// <summary>The per-task triage lock shared with the pool. A folder that is not a registered project has no workspace, so no lock.</summary>
    internal static Func<string, IDisposable>? TriageLockFor(ProjectTarget target, CliContext context)
    {
        if (target.Project is not { } project || target.Workspace is not { } workspace)
        {
            return null;
        }

        var locks = new TaskRunLock(workspace, context.IsProcessAlive);
        return id => locks.AcquireTriage(project.Key, id, "triage");
    }

    /// <summary>
    /// The integration branch a triage must read: the code earlier pool tasks merged lives there, not on the base
    /// branch. Null when the project has no integration branch (yet), integration is off, or the branch is gone.
    /// </summary>
    private static async Task<string?> IntegrationBaseAsync(ProjectTarget target, CancellationToken ct)
    {
        if (target.Project is not { } project || target.Workspace is not { } workspace
            || IntegrationService.StoredBranch(workspace, project.Key) is not { } branch)
        {
            return null;
        }

        var repoRoot = await GitClient.FindRepositoryRootAsync(target.RepoRoot, ct).ConfigureAwait(false);
        return repoRoot is not null && await new GitClient(repoRoot).BranchExistsAsync(branch, ct).ConfigureAwait(false) ? branch : null;
    }

    /// <summary>A triage reads the stored integration branch, so it says when that branch is behind its base. Never fails the triage.</summary>
    private static async Task WarnIfIntegrationBehindAsync(ProjectTarget target, CliContext context, CancellationToken ct)
    {
        try
        {
            if (target.Project is not { } project || target.Workspace is not { } workspace)
            {
                return;
            }

            var config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
            var repoRoot = await GitClient.FindRepositoryRootAsync(target.RepoRoot, ct).ConfigureAwait(false);
            if (repoRoot is null || !config.Pool.Integration.Enabled)
            {
                return;
            }

            var service = new IntegrationService(workspace, project.Key, new GitClient(repoRoot), config, GitClient.DefaultWorktreeRoot(repoRoot));
            if (await service.StalenessAsync(ct).ConfigureAwait(false) is { } stale)
            {
                await context.Out.WriteLineAsync("Warning: " + stale.Message).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is ConfigException or GitException or IOException)
        {
            // Only a warning: the triage itself reports a settings or git problem.
        }
    }

    /// <summary>
    /// The branch of the release a task belongs to, or null when the project defines no release or the task has none.
    /// A task that cannot be read gives null here: the run itself then says the task is missing.
    /// </summary>
    private static async Task<string?> ReleaseBranchOfAsync(ProjectTarget target, string itemId, CancellationToken ct)
    {
        AutopilotConfig config;
        try
        {
            config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
        }
        catch (ConfigException)
        {
            return null; // creating the pipeline reports the settings problem
        }

        if (config.Releases.Items.Count == 0 && string.IsNullOrWhiteSpace(config.Releases.BranchPattern))
        {
            return null;
        }

        var item = await ProjectServices.CreateModules(target.RepoRoot, config, target.DataFolder, target.LocalTasks).WorkItems.GetAsync(itemId, ct).ConfigureAwait(false);
        return item is null ? null : TaskBaseBranch.ReleaseBranchOf(config.Releases, target.RepoRoot, item.Labels, item.Iteration);
    }

    internal static async Task<int> WithPipelineAsync(ProjectTarget target, string? source, CliContext context, CancellationToken ct, Func<AutopilotPipeline, Task<int>> body, bool onIntegrationBranch = false, string? releaseOfItem = null, bool noPublish = false, bool announceDraft = false, bool buildsOnBaseBranch = false, Func<IWorkItemSource, IWorkItemSource>? wrapItems = null)
    {
        AutopilotPipeline pipeline;
        try
        {
            var integrationBranch = onIntegrationBranch ? await IntegrationBaseAsync(target, ct).ConfigureAwait(false) : null;
            if (integrationBranch is not null)
            {
                await WarnIfIntegrationBehindAsync(target, context, ct).ConfigureAwait(false);
            }

            // A run of one task builds on the branch of the task's release; a task without a release keeps the base branch.
            // Triage and investigate read that same branch, per task. 'run' builds every task on the base branch, so it reads that.
            var releaseBranch = releaseOfItem is null ? null : await ReleaseBranchOfAsync(target, releaseOfItem, ct).ConfigureAwait(false);
            pipeline = await ProjectServices.CreatePipelineAsync(target.RepoRoot, context, ct, source, target.DataFolder, target.LocalTasks,
                c => releaseBranch is not null ? c with { BaseBranch = releaseBranch } : integrationBranch is not null && c.Pool.Integration.Enabled ? c with { BaseBranch = integrationBranch } : c,
                TriageLockFor(target, context), wrapItems: wrapItems, noPublish: noPublish, announceDraft: announceDraft, readTaskRelease: !buildsOnBaseBranch,
                // A tracker project has no local tasks of its own, but its copies carry the answers a person gave in Autopilot.
                trackerCopies: ProjectServices.TrackerCopiesOf(target)).ConfigureAwait(false);
        }
        catch (ProjectSetupException ex)
        {
            await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return ExitCodes.Failure;
        }

        // A registered project stores the steps of its runs in the workspace (a triage started from the UI, too).
        if (target.Project is { } project && target.Workspace is { } workspace)
        {
            pipeline.AgentRunRecorder = new Autopilot.Core.Runs.AgentRunRecorder(new Autopilot.Core.Runs.AgentRunStore(workspace, project.Key));
        }

        return await body(pipeline).ConfigureAwait(false);
    }

    internal static async Task PrintTriageAsync(TextWriter output, IReadOnlyList<TriageItemResult> results, bool local = false)
    {
        if (results.Count == 0)
        {
            await output.WriteLineAsync("No open work items. Add task files to .autopilot/tasks/.").ConfigureAwait(false);
            return;
        }

        await output.WriteLineAsync().ConfigureAwait(false);
        await output.WriteLineAsync("Triage").ConfigureAwait(false);
        foreach (var result in results)
        {
            if (result.Triage is null)
            {
                await output.WriteLineAsync($"  {result.WorkItemId}  ERROR        {result.Title}").ConfigureAwait(false);
                await output.WriteLineAsync($"        {result.Error}").ConfigureAwait(false);
                continue;
            }

            var label = TriageStore.Label(result.Triage.Label);
            var risk = result.Triage.Risk.ToString().ToLowerInvariant();
            await output.WriteLineAsync($"  {result.WorkItemId}  {label,-11}  {result.Title} (risk {risk})").ConfigureAwait(false);
            await output.WriteLineAsync($"        {result.Triage.Reason}").ConfigureAwait(false);
            if (local)
            {
                await output.WriteLineAsync(result.LocalAnswerCount is > 0 and var count
                    ? $"        Local answers in the triage prompt: {count}."
                    : "        Local answers in the triage prompt: none found.").ConfigureAwait(false);
            }

            if (result.AskedAgain)
            {
                await output.WriteLineAsync("        The question was asked again although it was answered: triage ignored the answer even when it was run again with it.").ConfigureAwait(false);
            }
        }

        var ready = results.Count(r => r.Triage?.Label == TriageLabel.AgentReady);
        await output.WriteLineAsync($"{ready} agent-ready, {results.Count(r => r.Triage?.Label == TriageLabel.NeedsHuman)} needs-human, {results.Count(r => r.Triage is null)} error(s). Details in .autopilot/out/triage/.").ConfigureAwait(false);
    }

    public static async Task PrintImplementAsync(TextWriter output, ImplementResult result)
    {
        var outcome = result.Outcome switch
        {
            ImplementOutcome.Published => "PUBLISHED, waiting for a person",
            ImplementOutcome.Rejected => "REJECTED",
            ImplementOutcome.NotReady => "NOT READY",
            ImplementOutcome.NotFound => "NOT FOUND",
            _ => "FAILED",
        };
        await output.WriteLineAsync($"{result.WorkItemId}: {outcome}").ConfigureAwait(false);
        await output.WriteLineAsync($"  {result.Message}").ConfigureAwait(false);
        if (result.Decision is { Findings.Count: > 0 } decision)
        {
            foreach (var finding in decision.Findings)
            {
                await output.WriteLineAsync($"  - [{finding.RuleId}] {finding.Message}{(finding.HighRisk ? " (high risk)" : string.Empty)}").ConfigureAwait(false);
            }
        }

        if (result.Decision is { Limits.Count: > 0 } limited)
        {
            foreach (var limit in limited.Limits)
            {
                await output.WriteLineAsync($"  Limit: {limit.Text}").ConfigureAwait(false);
            }
        }

        if (result.Decision is { Warnings.Count: > 0 } warned)
        {
            foreach (var warning in warned.Warnings)
            {
                await output.WriteLineAsync($"  - warning [{warning.RuleId}] {warning.Message}").ConfigureAwait(false);
            }
        }

        if (result.BranchName is not null)
        {
            await output.WriteLineAsync($"  Branch: {result.BranchName}").ConfigureAwait(false);
        }

        if (result.Location is not null)
        {
            await output.WriteLineAsync($"  Files:  {result.Location}").ConfigureAwait(false);
        }
    }
}
