using System.CommandLine;
using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Jobs;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Cli.Commands;

/// <summary>
/// <c>list</c>, <c>pool</c>, <c>job</c>, <c>schedule</c>, <c>stats</c>, <c>runs</c> and <c>decide</c>. Each one only
/// parses its arguments and prints; the work is done by the services in Autopilot.Core.
/// </summary>
public static class BackendCommands
{
    private static readonly JsonSerializerOptions Json = Autopilot.Core.SharedFormats.IndentedWebJson;

    public static IEnumerable<Command> Create(ProjectOptions options, CliContext context) =>
    [
        CreateList(options, context),
        CreatePool(options, context),
        CreateJob(options, context),
        CreateSchedule(options, context),
        CreateRuns(options, context),
        CreateStats(options, context),
        CreateDecide(options, context),
    ];

    private static Option<bool> JsonOption() => new("--json") { Description = "Print JSON." };

    private static ProjectRunLock LockFor(CliContext context, Workspace workspace) => new(workspace, context.IsProcessAlive);

    // ---------- list ----------

    private static Command CreateList(ProjectOptions options, CliContext context)
    {
        var json = JsonOption();
        var source = new Option<string?>("--source") { Description = "'local' reads the work items from the workspace task files even when the project uses a tracker." };
        source.AcceptOnlyFromAmong(ProjectServices.LocalSource);
        var command = new Command("list", "List the open work items with stored triage (stale when the text changed), last run and pool membership.") { json, source };
        command.SetAction(async (parse, ct) =>
        {
            var target = options.Resolve(parse);
            AutopilotConfig config;
            try
            {
                config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
            }
            catch (ConfigException ex)
            {
                await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            IWorkItemSource items;
            try
            {
                items = string.Equals(parse.GetValue(source), ProjectServices.LocalSource, StringComparison.Ordinal)
                    ? ProjectServices.CreateLocalModules(target.RepoRoot, target.DataFolder, target.LocalTasks).WorkItems
                    : ProjectServices.CreateModules(target.RepoRoot, config, target.DataFolder, target.LocalTasks).WorkItems;
            }
            catch (ProjectSetupException ex)
            {
                await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            PoolService? pool = null;
            RunStore? runs = null;
            if (target.Project is not null && target.Workspace is not null)
            {
                pool = new PoolService(target.Workspace, target.Project.Key);
                runs = new RunStore(target.Workspace, target.Project.Key);
            }

            var entries = await new WorkItemListService(items, new TriageStore(target.RepoRoot, target.DataFolder), pool, runs).ListAsync(ct).ConfigureAwait(false);
            if (parse.GetValue(json))
            {
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(entries, Json)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            if (entries.Count == 0)
            {
                await context.Out.WriteLineAsync("No open work items.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            foreach (var e in entries)
            {
                var triage = e.Triage is null ? "not triaged" : e.Triage.Label + (e.Triage.Stale ? " (stale)" : string.Empty);
                var run = e.LastRun is null ? "no run" : $"run {e.LastRun.Id} {e.LastRun.Outcome}";
                var pooled = e.InPool ? $"pool #{e.PoolPosition}" : "-";
                await context.Out.WriteLineAsync($"{e.Id,-8} {triage,-22} {pooled,-9} {run,-22} {e.Title}").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        return command;
    }

    // ---------- pool ----------

    private static Command CreatePool(ProjectOptions options, CliContext context)
    {
        var command = new Command("pool", "The queue of work items for the agent. 'pool run' works through it one item at a time.");

        var ids = new Argument<string[]>("id") { Description = "Work item ids.", Arity = ArgumentArity.OneOrMore };
        var requireLabel = new Option<string?>("--require-label") { Description = "Refuse, and change nothing, unless every task has this label. A scheduled run is allowed to add and move only tasks with its label." };
        var add = new Command("add", "Add work items to the end of the pool.") { ids, requireLabel };
        add.SetAction(async (parse, _) =>
        {
            var target = options.Resolve(parse);
            var (project, workspace) = target.RequireRegistered();
            var refusal = LabelRefusal(workspace, project.Key, parse.GetRequiredValue(ids), parse.GetValue(requireLabel));
            if (refusal is not null)
            {
                await context.Error.WriteLineAsync(refusal).ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            var pool = new PoolService(workspace, project.Key);
            var localTasks = new LocalTaskService(workspace, project.Key);
            var skipped = 0;
            string? firstAdded = null;
            var given = parse.GetRequiredValue(ids);
            foreach (var id in given)
            {
                // A task labelled person is for a person: the pool never takes it.
                if (LocalTaskService.TryParseNumber(id, out var number) && localTasks.Get(number) is { } task && PersonTasks.HasLabel(task.Labels))
                {
                    skipped++;
                    await context.Out.WriteLineAsync(PersonTasks.Refusal(id)).ConfigureAwait(false);
                    continue;
                }

                new Autopilot.Core.Pool.PushedHeadStore(workspace, project.Key).ClearRemoved(id);
                var isNew = pool.Add(id);
                if (isNew && new PoolStateStore(workspace, project.Key) is { } store && store.Parked().Any(p => p.WorkItemId == id))
                {
                    // Put back in the queue: the old parked entry goes, as "pool unpark" removes it.
                    store.Unpark(id);
                }

                await context.Out.WriteLineAsync(isNew ? $"Added {id}." : $"{id} is already in the pool.").ConfigureAwait(false);
                firstAdded ??= isNew ? id : null;
            }

            // ADR 0204 and the intake-review ADR: a task queued from the command line starts a run when none is alive.
            if (firstAdded is not null)
            {
                await context.Out.WriteLineAsync(IntakePoolAutoStart.Sentence(context, target, new PoolStateStore(workspace, project.Key), pool, firstAdded, TimeProvider.System)).ConfigureAwait(false);
            }

            return skipped == given.Length ? ExitCodes.Failure : ExitCodes.Ok;
        });
        command.Subcommands.Add(add);

        var removeId = new Argument<string>("id") { Description = "Work item id." };
        var remove = new Command("remove", "Take a work item out of the pool.") { removeId };
        remove.SetAction(async (parse, _) =>
        {
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var id = parse.GetRequiredValue(removeId);
            var removed = new PoolService(workspace, project.Key).Remove(id);
            if (removed)
            {
                // ADR 0269: the conflict look does not put the task back until a person adds it again.
                new Autopilot.Core.Pool.PushedHeadStore(workspace, project.Key).MarkRemovedByPerson(id);
            }

            await context.Out.WriteLineAsync(removed ? $"Removed {id}." : $"{id} is not in the pool.").ConfigureAwait(false);
            return removed ? ExitCodes.Ok : ExitCodes.Failure;
        });
        command.Subcommands.Add(remove);

        var json = JsonOption();
        var list = new Command("list", "Show the pool in run order: started tasks first, then the rest in list order.") { json };
        list.SetAction(async (parse, _) =>
        {
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            // ADR 0075: the order the pool really takes the tasks in, started tasks first.
            var entries = new PoolService(workspace, project.Key).RunOrder(new PoolStateStore(workspace, project.Key).StartedTasks());
            if (parse.GetValue(json))
            {
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(entries, Json)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            if (entries.Count == 0)
            {
                await context.Out.WriteLineAsync("The pool is empty. Add items with 'autopilot pool add <id>'.").ConfigureAwait(false);
            }

            // The number is the place in the pool list (what 'pool move' takes); a started task goes first whatever its place.
            foreach (var entry in entries)
            {
                await context.Out.WriteLineAsync($"{entry.Position,3}. {entry.WorkItemId}{(entry.Started ? "  (started: runs first)" : string.Empty)}{(entry.Urgent ? "  (urgent)" : string.Empty)}").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        command.Subcommands.Add(list);

        var moveId = new Argument<string>("id") { Description = "Work item id." };
        var position = new Argument<int>("position") { Description = "New 1-based position." };
        var moveRequireLabel = new Option<string?>("--require-label") { Description = "Refuse, and change nothing, unless the task has this label." };
        var move = new Command("move", "Move a work item to a position in the pool.") { moveId, position, moveRequireLabel };
        move.SetAction(async (parse, _) =>
        {
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var id = parse.GetRequiredValue(moveId);
            var refusal = LabelRefusal(workspace, project.Key, [id], parse.GetValue(moveRequireLabel));
            if (refusal is not null)
            {
                await context.Error.WriteLineAsync(refusal).ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            var moved = new PoolService(workspace, project.Key).Move(id, parse.GetRequiredValue(position));
            await context.Out.WriteLineAsync(moved ? $"Moved {id}." : $"{id} is not in the pool.").ConfigureAwait(false);
            return moved ? ExitCodes.Ok : ExitCodes.Failure;
        });
        command.Subcommands.Add(move);

        var clear = new Command("clear", "Empty the pool.");
        clear.SetAction(async (parse, _) =>
        {
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            await context.Out.WriteLineAsync($"Removed {new PoolService(workspace, project.Key).Clear()} item(s).").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        command.Subcommands.Add(clear);

        var limit = new Option<int?>("--limit") { Description = "Try at most this many items; the rest stay in the pool." };
        var extra = PoolUnattendedCommands.RunOptions.Create();
        var run = new Command("run", $"Implement the pool, up to pool.concurrency agents at a time. Stops on infrastructure errors. Task PRs go into the integration branch (pool.integration), never into the base branch. Writes {PoolRunner.ReportFileName} to the project's workspace folder. Exit code 0 when nothing was rejected or stopped.") { limit, extra.Unattended, extra.Until, extra.OnlyOn, extra.Scheduled, extra.ResumeLimit, extra.IntegrationBranch, extra.Release, extra.LinkTasks, extra.StartedBy, extra.UntilAt };
        var flags = new ModelFlags();
        flags.AddTo(run);
        run.SetAction(async (parse, ct) =>
        {
            var runContext = flags.Apply(parse, context);
            var max = parse.GetValue(limit);
            if (max is <= 0)
            {
                throw new UsageException("--limit must be greater than 0.");
            }

            // ADR 0225: a run the scheduler starts leaves a failure file when it cannot open the workspace, each start under its own name.
            var resume = parse.GetValue(extra.ResumeLimit);
            var target = NightJobFailureFile.Open(options, parse, resume ? ScheduleFailureMarkers.ResumeJob : ScheduleFailureMarkers.PoolJob, parse.GetValue(extra.Scheduled) || resume);
            target.RequireRegistered();
            return await PoolUnattendedCommands.RunPoolAsync(target, runContext, extra, max, parse.GetValue(extra.Unattended), parse.GetValue(extra.Until),
                parse.GetValue(extra.OnlyOn), parse.GetValue(extra.Scheduled), parse.GetValue(extra.ResumeLimit), parse.GetValue(extra.IntegrationBranch), parse.GetValue(extra.Release), parse.GetValue(extra.LinkTasks), parse.GetValue(extra.StartedBy), parse.GetValue(extra.UntilAt), ct).ConfigureAwait(false);
        });
        command.Subcommands.Add(run);
        PoolUnattendedCommands.AddTo(command, options, context);
        return command;
    }

    /// <summary>
    /// Why <c>pool add</c> or <c>pool move</c> with <c>--require-label</c> must refuse: the first task that does not exist or
    /// lacks the label. Null when no label is required or every task has it.
    /// </summary>
    private static string? LabelRefusal(Workspace workspace, string projectKey, IEnumerable<string> taskIds, string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return null;
        }

        var tasks = new LocalTaskService(workspace, projectKey);
        foreach (var id in taskIds)
        {
            var task = LocalTaskService.TryParseNumber(id, out var number) ? tasks.Get(number) : null;
            if (task is null)
            {
                return $"Refused: there is no task \"{id}\" in project {projectKey}, so it cannot be checked for the label \"{label}\". The pool is unchanged.";
            }

            if (!task.Labels.Contains(label.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                return $"Refused: task {task.Number} does not have the label \"{label}\". The pool is unchanged.";
            }
        }

        return null;
    }

    private static async Task<Autopilot.Core.Pipeline.AutopilotPipeline?> TryCreatePipelineAsync(ProjectTarget target, CliContext context, CancellationToken ct)
    {
        try
        {
            return await ProjectServices.CreatePipelineAsync(target.RepoRoot, context, ct, null, target.DataFolder, target.LocalTasks,
                trackerCopies: ProjectServices.TrackerCopiesOf(target)).ConfigureAwait(false);
        }
        catch (ProjectSetupException ex)
        {
            await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return null;
        }
    }

    // ---------- job ----------

    private static Command CreateJob(ProjectOptions options, CliContext context)
    {
        var command = new Command("job", "Background implement jobs started with 'autopilot implement <id> --detach'.");

        var json = JsonOption();
        var list = new Command("list", "List the jobs, newest first.") { json };
        list.SetAction(async (parse, _) =>
        {
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var jobs = new JobService(workspace, project.Key, context.IsProcessAlive).List();
            if (parse.GetValue(json))
            {
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(jobs, Json)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            if (jobs.Count == 0)
            {
                await context.Out.WriteLineAsync("No jobs.").ConfigureAwait(false);
            }

            foreach (var job in jobs)
            {
                await context.Out.WriteLineAsync($"{job.Id}  {job.Status.ToString().ToLowerInvariant(),-9} {job.WorkItemId,-8} {job.Step ?? "-"}").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        command.Subcommands.Add(list);

        var showId = new Argument<string>("id") { Description = "Job id." };
        var showJson = JsonOption();
        var lines = new Option<int?>("--log") { Description = "Also print the last N lines of the job's log (default 20 with --log)." };
        var show = new Command("show", "Show one job.") { showId, showJson, lines };
        show.SetAction(async (parse, ct) =>
        {
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var jobs = new JobService(workspace, project.Key, context.IsProcessAlive);
            var id = parse.GetRequiredValue(showId);
            var job = jobs.Get(id) ?? throw new UsageException($"There is no job \"{id}\" in project {project.Key}.");
            if (parse.GetValue(showJson))
            {
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(job, Json)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            await context.Out.WriteLineAsync($"Job:       {job.Id}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Work item: {job.WorkItemId}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Status:    {job.Status.ToString().ToLowerInvariant()}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Step:      {job.Step ?? "-"}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Started:   {job.StartedAt?.ToString("u") ?? "-"}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Finished:  {job.FinishedAt?.ToString("u") ?? "-"}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Log:       {job.LogPath}").ConfigureAwait(false);
            if (job.Message is not null)
            {
                await context.Out.WriteLineAsync($"Message:   {job.Message}").ConfigureAwait(false);
            }

            if (parse.GetResult(lines) is not null)
            {
                await context.Out.WriteLineAsync(await jobs.ReadLogAsync(id, parse.GetValue(lines) ?? 20, ct).ConfigureAwait(false)).ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        command.Subcommands.Add(show);

        var cancelId = new Argument<string>("id") { Description = "Job id." };
        var cancel = new Command("cancel", "Stop this one job. Other jobs keep running.") { cancelId };
        cancel.SetAction(async (parse, _) =>
        {
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var id = parse.GetRequiredValue(cancelId);
            var jobs = new JobService(workspace, project.Key, context.IsProcessAlive);
            var cancelled = jobs.Cancel(id, context.ProcessKiller ?? new ProcessTreeKiller(), LockFor(context, workspace));
            await context.Out.WriteLineAsync(cancelled ? $"Cancelled job {id}." : $"Job {id} is not running (or does not exist).").ConfigureAwait(false);
            return cancelled ? ExitCodes.Ok : ExitCodes.Failure;
        });
        command.Subcommands.Add(cancel);
        return command;
    }

    // ---------- schedule ----------

    private static Command CreateSchedule(ProjectOptions options, CliContext context)
    {
        var command = new Command("schedule", "Run the pool every night. Windows Task Scheduler for the current user, a crontab line elsewhere.");

        var at = new Option<string>("--at") { Description = "When to start: a time of day, HH:mm (24 hours, local time), or a date and time \"yyyy-MM-dd HH:mm\".", Required = true };
        var limit = new Option<int?>("--limit") { Description = "Try at most this many items per run." };
        var repeat = new Option<string?>("--repeat") { Description = "none, daily, weekdays, or days such as mon,wed,fri. With a date the default is none; with only a time it is daily." };
        var until = new Option<string?>("--until") { Description = "Start no new task after this time of day, HH:mm." };
        var unattended = new Option<bool>("--unattended") { Description = "Run without a person (the pool master answers questions). The default follows pool.unattended." };
        var yes = new Option<bool>("--yes") { Description = "Install the schedule. Without it only the plan is printed." };
        var set = new Command("set", "Plan or install a scheduled run of the pool.") { at, limit, repeat, until, unattended, yes };
        set.SetAction(async (parse, ct) =>
        {
            var target = options.Resolve(parse);
            var (project, workspace) = target.RequireRegistered();
            var service = new ScheduleService(workspace, project.Key, SchedulerFor(context), null, JobDefaults.WorkingDirectory(workspace));
            var when = parse.GetRequiredValue(at);
            var program = ProgramCommandLine(context, project.Key, workspace);
            var poolUnattended = false;
            try
            {
                poolUnattended = ConfigLoader.Load(target.RepoRoot, target.DataFolder).Pool.Unattended;
            }
            catch (ConfigException)
            {
                // The plan does not need the settings; the run reads them again.
            }

            var wantsUnattended = parse.GetValue(unattended) || poolUnattended;
            var plan = when.Contains(' ', StringComparison.Ordinal) || parse.GetValue(repeat) is not null || parse.GetValue(until) is not null || wantsUnattended
                ? service.Plan(new ScheduleRequest(when, parse.GetValue(repeat), parse.GetValue(until), parse.GetValue(limit), wantsUnattended), program)
                : service.Plan(when, parse.GetValue(limit), program);
            await context.Out.WriteLineAsync(plan.ToString()).ConfigureAwait(false);
            if (!parse.GetValue(yes))
            {
                await context.Out.WriteLineAsync("Nothing was installed. Add --yes to install it.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            var note = await service.SetAsync(plan, ct).ConfigureAwait(false);
            await context.Out.WriteLineAsync("Installed.").ConfigureAwait(false);
            if (note is not null)
            {
                await context.Error.WriteLineAsync(note).ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        command.Subcommands.Add(set);

        var reinstallYes = new Option<bool>("--yes") { Description = "Install the missing jobs. Without it only the list is printed." };
        var reinstall = new Command("reinstall", "Install again the night schedule and the prompt schedules that are on but have no job in the scheduler (for example after the workspace moved). Schedules a person turned off are left alone.") { reinstallYes };
        reinstall.SetAction(async (parse, ct) =>
        {
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var scheduler = SchedulerFor(context);
            var all = await MissingSchedules.ListAsync(workspace, project.Key, scheduler, ct).ConfigureAwait(false);
            if (all.Count == 0)
            {
                await context.Out.WriteLineAsync($"Project {project.Key} has no stored schedule that is on.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            await context.Out.WriteLineAsync($"Schedules of project {project.Key} that are on:").ConfigureAwait(false);
            foreach (var (schedule, installed) in all)
            {
                await context.Out.WriteLineAsync($"  {schedule.Description}: " + (installed ? "installed" : "NOT installed, will be installed")).ConfigureAwait(false);
            }

            var missing = all.Where(s => !s.Installed).Select(s => s.Schedule).ToList();
            if (missing.Count == 0)
            {
                await context.Out.WriteLineAsync("Nothing to install.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            if (!parse.GetValue(reinstallYes))
            {
                await context.Out.WriteLineAsync("Nothing was installed. Add --yes to install them.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            var notes = await MissingSchedules.InstallAsync(workspace, project.Key, scheduler, ProgramCommandLine(context, project.Key, workspace), missing, ct).ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Installed {missing.Count} schedule(s).").ConfigureAwait(false);
            foreach (var note in notes)
            {
                await context.Error.WriteLineAsync(note).ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        command.Subcommands.Add(reinstall);

        var catchUp = new Command("catch-up", "Start the scheduled run now when it was missed (the computer was off) and its stop time has not passed.");
        catchUp.SetAction(async (parse, ct) =>
        {
            // The catch-up job is only started by the scheduler, so it always leaves a failure file (ADR 0225).
            var (project, workspace) = NightJobFailureFile.Open(options, parse, ScheduleFailureMarkers.CatchUpJob, true).RequireRegistered();
            var service = new ScheduleService(workspace, project.Key, SchedulerFor(context));
            var missed = await service.MissedAsync(ct).ConfigureAwait(false);
            if (missed is null)
            {
                await context.Out.WriteLineAsync("No scheduled run was missed.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            await context.Out.WriteLineAsync($"A scheduled run was missed ({missed.When}). Starting it now.").ConfigureAwait(false);
            var result = await Autopilot.Core.Process.ShellRunner.RunMissedAsync(missed.Command, Environment.CurrentDirectory, ct).ConfigureAwait(false);
            await context.Out.WriteLineAsync(result.StandardOutput).ConfigureAwait(false);
            return result.Succeeded ? ExitCodes.Ok : ExitCodes.Failure;
        });
        command.Subcommands.Add(catchUp);

        var showId = PromptScheduleCommands.OptionalId("A prompt schedule's id. Without it, the pool's night schedule is shown.");
        var show = new Command("show", "Show the night schedule, or with an id a prompt schedule and its runs.") { showId };
        show.SetAction(async (parse, ct) =>
        {
            if (parse.GetValue(showId) is { } promptId)
            {
                return await PromptScheduleCommands.ShowAsync(promptId, options, parse, context).ConfigureAwait(false);
            }

            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var state = await new ScheduleService(workspace, project.Key, SchedulerFor(context)).ShowAsync(ct).ConfigureAwait(false);
            if (state is null)
            {
                await context.Out.WriteLineAsync("No night schedule.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            await context.Out.WriteLineAsync(state.Plan.ToString()).ConfigureAwait(false);
            if (state.OsError is not null)
            {
                await context.Out.WriteLineAsync($"Installed: unknown. {state.Plan.SchedulerDescription} could not be read: {state.OsError}").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            await context.Out.WriteLineAsync(state.InstalledInOs
                ? "It is installed."
                : $"It is NOT installed in {state.Plan.SchedulerDescription} any more. Run 'schedule set' again.").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        command.Subcommands.Add(show);

        var removeId = PromptScheduleCommands.OptionalId("A prompt schedule's id. Without it, the pool's night schedule is removed.");
        var remove = new Command("remove", "Remove the night schedule, or with an id a prompt schedule and its runs.") { removeId };
        remove.SetAction(async (parse, ct) =>
        {
            if (parse.GetValue(removeId) is { } promptId)
            {
                return await PromptScheduleCommands.RemoveAsync(promptId, options, parse, context).ConfigureAwait(false);
            }

            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var service = new ScheduleService(workspace, project.Key, SchedulerFor(context));
            var removed = await service.RemoveAsync(ct).ConfigureAwait(false);
            await context.Out.WriteLineAsync(removed ? "Removed the night schedule." : "There was no night schedule.").ConfigureAwait(false);
            if (service.RemoveNote is { } note)
            {
                await context.Error.WriteLineAsync(note).ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        command.Subcommands.Add(remove);
        PromptScheduleCommands.AddTo(command, options, context);
        return command;
    }

    internal static IScheduler SchedulerFor(CliContext context) =>
        context.Scheduler ?? (OperatingSystem.IsWindows() ? new WindowsTaskScheduler() : new CronScheduler());

    /// <summary>The program with the global options a scheduled or detached run needs, quoted for a command line.</summary>
    internal static string ProgramCommandLine(CliContext context, string projectKey, Workspace workspace)
    {
        var (file, arguments) = ProgramLocation.Current(context);
        return JobDefaults.CommandLine(file, arguments, projectKey, workspace.Root);
    }

    // ---------- runs, stats, decide ----------

    private static Command CreateRuns(ProjectOptions options, CliContext context)
    {
        var json = JsonOption();
        var limit = new Option<int?>("--limit") { Description = "Show only the newest N runs." };
        var command = new Command("runs", "List the implement runs: the gate's verdict and what a person decided.") { json, limit };
        command.SetAction(async (parse, _) =>
        {
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var runs = new RunStore(workspace, project.Key).List(null, parse.GetValue(limit));
            if (parse.GetValue(json))
            {
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(runs, Json)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            if (runs.Count == 0)
            {
                await context.Out.WriteLineAsync("No runs yet.").ConfigureAwait(false);
            }

            var regressions = new RegressionStore(workspace, project.Key).Counts();
            foreach (var r in runs)
            {
                await context.Out.WriteLineAsync($"{r.Id,4}  {r.WorkItemId,-8} {r.Outcome,-10} gate {r.GateVerdict ?? "-",-9} person {r.DecisionText ?? "-"} regressions {regressions.GetValueOrDefault(r.WorkItemId)}").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command CreateStats(ProjectOptions options, CliContext context)
    {
        var json = JsonOption();
        var days = new Option<int>("--days") { Description = "Period of the review outcomes: the last N days (default 30).", DefaultValueFactory = _ => 30 };
        var command = new Command("stats", "How often the gate and the person agreed (the base for trust levels), and how review findings ended (fixed, wrong, open) and how many rounds tasks took.") { json, days };
        command.SetAction(async (parse, _) =>
        {
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var stats = new RunStore(workspace, project.Key).Stats();
            var period = Math.Max(1, parse.GetValue(days));
            var review = Autopilot.Core.Review.ReviewOutcomeStats.Of(Autopilot.Core.Sync.TaskEventLog.For(workspace, project.Key).Since(TimeProvider.System.GetUtcNow().AddDays(-period)));
            if (parse.GetValue(json))
            {
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    stats.TotalRuns, stats.GatePassed, stats.GateRejected, stats.Decided, stats.Agreed, stats.GateTooLenient, stats.GateTooStrict, stats.AgreementRate, stats.Regressions, stats.AgreedWithChanges, stats.Derived,
                    Review = new
                    {
                        Days = period, review.Tasks, review.TasksPassed, review.Findings, review.Fixed, review.RejectedAsWrong, review.StillOpen, review.Dismissed,
                        review.FixedShare, review.RejectedShare, review.DismissedShare,
                        RoundsPerTask = review.RoundsPerTask.ToDictionary(kv => kv.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), kv => kv.Value),
                    },
                }, Json)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            await context.Out.WriteLineAsync($"Runs: {stats.TotalRuns} (gate passed {stats.GatePassed}, rejected {stats.GateRejected})").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Regressions after merge: {stats.Regressions}").ConfigureAwait(false);
            await context.Out.WriteLineAsync(stats.Decided == 0
                ? "No decision yet. It is worked out from what happens to a change (merged, changed by a person, taken out, reverted, closed); 'autopilot decide <run-id> merged|rejected' overrides it."
                : $"Decisions: {stats.Decided} ({stats.Derived} worked out from what happened to the change, {stats.Decided - stats.Derived} set by a person). " +
                  $"Agreed with the gate: {stats.Agreed} ({stats.AgreementRate:P0}), {stats.AgreedWithChanges} of the merged ones after a person changed them. " +
                  $"Gate too lenient: {stats.GateTooLenient}. Gate too strict: {stats.GateTooStrict}.").ConfigureAwait(false);
            await context.Out.WriteLineAsync(review.Tasks == 0
                ? $"Review outcomes, last {period} days: no reviewed task yet."
                : $"Review outcomes, last {period} days: {review.Tasks} tasks ({review.TasksPassed} passed). Findings {review.Findings}: fixed {review.FixedShare:P0}, " +
                  $"rejected as wrong {review.RejectedShare:P0}, still open {review.StillOpen}; dismissed as not important {review.Dismissed} ({review.DismissedShare:P0} of all remarks). " +
                  "Rounds per task: " + string.Join(", ", review.RoundsPerTask.Select(kv => $"{kv.Key} round(s): {kv.Value}")) + ".").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command CreateDecide(ProjectOptions options, CliContext context)
    {
        var id = new Argument<long>("run-id") { Description = "Run id from 'autopilot runs'." };
        var decision = new Argument<string>("decision") { Description = "What the person did with the draft." };
        decision.AcceptOnlyFromAmong("merged", "rejected");
        var command = new Command("decide", "Record whether a person merged or rejected a run's draft, so agreement with the gate can be counted.") { id, decision };
        command.SetAction(async (parse, _) =>
        {
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var runId = parse.GetRequiredValue(id);
            var recorded = new RunStore(workspace, project.Key).RecordDecision(runId, Enum.Parse<HumanDecision>(parse.GetRequiredValue(decision), ignoreCase: true));
            await context.Out.WriteLineAsync(recorded ? $"Recorded for run {runId}." : $"There is no run {runId} in project {project.Key}.").ConfigureAwait(false);
            return recorded ? ExitCodes.Ok : ExitCodes.Failure;
        });
        return command;
    }
}

/// <summary>Finds the program that detached and scheduled runs start.</summary>
public static class ProgramLocation
{
    public static (string File, IReadOnlyList<string> Arguments) Current(CliContext context)
    {
        if (context.Program is { } given)
        {
            return given;
        }

        var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot tell which program is running.");
        var entry = System.Reflection.Assembly.GetEntryAssembly()?.Location;
        if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(entry))
        {
            var appHost = HookCommandLine.AppHostPath(entry, OperatingSystem.IsWindows());
            return appHost is not null && File.Exists(appHost) ? (appHost, []) : (processPath, [entry]);
        }

        return (processPath, []);
    }
}
