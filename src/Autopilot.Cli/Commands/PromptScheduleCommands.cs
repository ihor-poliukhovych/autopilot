using System.CommandLine;
using System.Globalization;
using Autopilot.ClaudeCode;
using Autopilot.Core.Config;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Settings;
using Autopilot.Core.Updates;
using Autopilot.Core.Workspace;

namespace Autopilot.Cli.Commands;

/// <summary>
/// <c>schedule add / list / show &lt;id&gt; / run &lt;id&gt; / remove &lt;id&gt;</c>: prompts that Autopilot runs as headless agents in the
/// project's repository folder. <c>schedule show</c> and <c>remove</c> without an id are the pool's night schedule.
/// </summary>
internal static class PromptScheduleCommands
{
    public static Argument<string?> OptionalId(string description) =>
        new("id") { Description = description, Arity = ArgumentArity.ZeroOrOne };

    public static void AddTo(Command schedule, ProjectOptions options, CliContext context)
    {
        schedule.Subcommands.Add(Add(options, context));
        schedule.Subcommands.Add(Update(options, context));
        schedule.Subcommands.Add(PassEnv(options, context));
        schedule.Subcommands.Add(List(options, context));
        schedule.Subcommands.Add(Run(options, context));
        schedule.Subcommands.Add(Switch("on", true, options, context));
        schedule.Subcommands.Add(Switch("off", false, options, context));
        schedule.Subcommands.Add(Import(options, context));
        schedule.Subcommands.Add(Tick(options, context));
    }

    private static Command Import(ProjectOptions options, CliContext context)
    {
        var dryRun = new Option<bool>("--dry-run") { Description = "Only list what would be created." };
        var command = new Command("import", "Copy the project's Claude app scheduled tasks into schedules, once. They start off.") { dryRun };
        command.SetAction(async (parse, _) =>
        {
            var target = options.Resolve(parse);
            var (project, workspace) = target.RequireRegistered();
            var store = new PromptScheduleStore(workspace, project.Key);
            var importer = new ClaudeAppImporter(context.ClaudeTasksFolder ?? ClaudeAppImporter.DefaultTasksFolder(), target.RepoRoot);
            var dry = parse.GetValue(dryRun);
            var candidates = importer.Candidates(store);
            if (dry)
            {
                await context.Out.WriteLineAsync($"Claude app tasks that can be imported into {project.Key} (dry run, nothing is created):").ConfigureAwait(false);
                foreach (var c in candidates.Where(c => c.Importable && !c.Imported))
                {
                    var folders = c.ExtraWriteFolders.Count == 0 ? string.Empty : $"; may write to {string.Join(", ", c.ExtraWriteFolders)}";
                    await context.Out.WriteLineAsync($"  {(c.Ticked ? "[x]" : "[ ]")} {c.TaskId} ({c.When}){(c.Ticked ? string.Empty : " offered, not ticked")}{folders}").ConfigureAwait(false);
                }

                foreach (var c in candidates.Where(c => c.Imported))
                {
                    await context.Out.WriteLineAsync($"  imported already: {c.TaskId}").ConfigureAwait(false);
                }

                foreach (var c in candidates.Where(c => !c.Importable))
                {
                    await context.Out.WriteLineAsync($"  cannot import: {c.TaskId}: {c.CannotImport}").ConfigureAwait(false);
                }

                return ExitCodes.Ok;
            }

            var created = importer.Import(store, null, false);
            foreach (var s in created)
            {
                await context.Out.WriteLineAsync($"Imported {s.Id} ({s.When}), off.").ConfigureAwait(false);
            }

            if (created.Count == 0)
            {
                await context.Out.WriteLineAsync("Nothing new to import.").ConfigureAwait(false);
            }
            else
            {
                await context.Out.WriteLineAsync("Turn each one off in the Claude app, then on here with 'schedule on <id>'.").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        return command;
    }

    private static PromptScheduleJobs Jobs(ProjectOptions options, ParseResult parse, CliContext context)
    {
        var (project, workspace) = options.Resolve(parse).RequireRegistered();
        return new PromptScheduleJobs(new PromptScheduleStore(workspace, project.Key), BackendCommands.SchedulerFor(context), project.Key, BackendCommands.ProgramCommandLine(context, project.Key, workspace), JobDefaults.WorkingDirectory(workspace));
    }

    private static Command Switch(string name, bool enabled, ProjectOptions options, CliContext context)
    {
        var id = new Argument<string>("id") { Description = "The schedule's id." };
        var command = new Command(name, enabled ? "Turn a prompt schedule on: install its job in the operating system's scheduler." : "Turn a prompt schedule off: remove its job.") { id };
        command.SetAction(async (parse, ct) =>
        {
            var jobs = Jobs(options, parse, context);
            var scheduleId = parse.GetRequiredValue(id);
            if (enabled && scheduleId == ScheduleKinds.GithubIntakeId)
            {
                // The built-in intake takes its interval from intake.github.intervalMinutes, never from an older stored value.
                var target = options.Resolve(parse);
                var (project, workspace) = target.RequireRegistered();
                var store = new PromptScheduleStore(workspace, project.Key);
                if (store.Get(scheduleId) is { Kind: ScheduleKinds.GithubIntake } stored)
                {
                    var every = Math.Clamp(new ProjectSettingsService(target.RepoRoot, target.DataFolder).Read().Config.Intake.Github.IntervalMinutes,
                        ScheduleKinds.MinEveryMinutes, ScheduleKinds.MaxEveryMinutes);
                    if (stored.EveryMinutes != every)
                    {
                        store.Update(stored with { EveryMinutes = every });
                    }
                }
            }

            var done = await jobs.SetEnabledAsync(scheduleId, enabled, ct).ConfigureAwait(false);
            await context.Out.WriteLineAsync(enabled ? $"Schedule {done.Id} is on: {done.When}." : $"Schedule {done.Id} is off.").ConfigureAwait(false);
            if (enabled && done.ImportedFrom is { } from
                && new ClaudeAppImporter(context.ClaudeTasksFolder ?? ClaudeAppImporter.DefaultTasksFolder(), options.Resolve(parse).RepoRoot).StillOn(from))
            {
                await context.Error.WriteLineAsync(ClaudeAppImporter.WarningFor(from)).ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command Add(ProjectOptions options, CliContext context)
    {
        var id = new Option<string>("--id") { Description = "The schedule's id, a slug such as nightly-docs.", Required = true };
        var name = new Option<string>("--name") { Description = "The name shown in lists.", Required = true };
        var at = new Option<string>("--at") { Description = "Time of day, HH:mm (local time). Not needed with --on-event." };
        var repeat = new Option<string?>("--repeat") { Description = "daily (default), weekdays, days such as mon,wed, or none with --date." };
        var date = new Option<string?>("--date") { Description = "The date of a schedule that does not repeat, yyyy-MM-dd." };
        var promptFile = new Option<string?>("--prompt-file") { Description = "A file with the prompt, run unchanged." };
        var prompt = new Option<string?>("--prompt") { Description = "The prompt as text (use --prompt-file for a long one)." };
        var model = new Option<string?>("--model") { Description = "Claude model for this schedule. Default: the project's agent model." };
        var limit = new Option<int?>("--time-limit") { Description = $"Minutes after which a run is stopped (default {PromptSchedule.DefaultTimeLimitMinutes})." };
        var why = new Option<string?>("--why") { Description = "Once-only: why this exists. Put at the top of the prompt." };
        var nextStep = new Option<string?>("--next-step") { Description = "Once-only: what the agent should do. Put at the top of the prompt." };
        var onEvent = new Option<string?>("--on-event") { Description = $"Run on an event instead of a time: {string.Join(", ", ScheduleEventKinds.All)}." };
        var eventLabel = new Option<string?>("--label") { Description = $"The label of a {ScheduleEventKinds.TaskLabelled} trigger; for another event only tasks with this label fire it." };
        var eventSource = new Option<string?>("--source") { Description = "Only events of tasks from this source: github, azure-devops or local." };
        var eventReason = new Option<string?>("--reason") { Description = "Only events with this reason (task-closed, task-parked, task-failed, task-needs-human)." };
        var allow = new Option<string[]>("--allow-command") { Description = "An extra shell command this schedule's run may use, as a prefix such as \"mytool query\". Repeat for more. No shell operators and no autopilot command.", AllowMultipleArgumentsPerToken = false };
        var allowTool = new Option<string[]>("--allow-tool") { Description = "A web tool this schedule's run may use: WebFetch or WebSearch. WebFetch needs --web-host. Repeat for both.", AllowMultipleArgumentsPerToken = false };
        var webHost = new Option<string[]>("--web-host") { Description = "A host WebFetch may reach (and its subdomains), such as www.sec.gov. Repeat for more. Public https pages only.", AllowMultipleArgumentsPerToken = false };
        var every = EveryOption();
        var command = new Command("add", "Add a prompt schedule. It starts off.") { id, name, at, every, repeat, date, promptFile, prompt, model, limit, why, nextStep, onEvent, eventLabel, eventSource, eventReason, allow, allowTool, webHost };
        command.SetAction(async (parse, ct) =>
        {
            var jobs = Jobs(options, parse, context);
            string text;
            if (parse.GetValue(promptFile) is { } file)
            {
                if (!File.Exists(file))
                {
                    throw new UsageException($"The prompt file does not exist: {Path.GetFullPath(file)}");
                }

                text = await File.ReadAllTextAsync(file).ConfigureAwait(false);
            }
            else
            {
                text = parse.GetValue(prompt) ?? throw new UsageException("Give the prompt with --prompt-file <path> or --prompt <text>.");
            }

            var tools = parse.GetValue(allowTool) ?? [];
            if (tools.FirstOrDefault(t => t is not ("WebFetch" or "WebSearch")) is { } badTool)
            {
                throw new UsageException($"--allow-tool accepts WebFetch or WebSearch, not \"{badTool}\".");
            }

            var everyValue = parse.GetValue(every);
            CheckEvery(everyValue, parse.GetValue(at), parse.GetValue(onEvent), parse.GetValue(date));
            var repeatValue = parse.GetValue(repeat) ?? (parse.GetValue(date) is null ? ScheduleRepeats.Daily : ScheduleRepeats.None);
            // A new schedule starts off, so no job is installed yet; AddAsync installs one for a schedule that is on.
            var time = parse.GetValue(at) ?? (parse.GetValue(onEvent) is null && everyValue is null ? throw new UsageException("Give the time of day with --at HH:mm, or an interval with --every <minutes>.") : "00:00");
            var added = await jobs.AddAsync(new PromptSchedule(parse.GetRequiredValue(id), parse.GetRequiredValue(name), text, repeatValue, time)
            {
                Date = parse.GetValue(date),
                EveryMinutes = everyValue,
                Model = parse.GetValue(model),
                TimeLimitMinutes = parse.GetValue(limit) ?? PromptSchedule.DefaultTimeLimitMinutes,
                Why = parse.GetValue(why),
                NextStep = parse.GetValue(nextStep),
                EventKind = parse.GetValue(onEvent),
                EventLabel = parse.GetValue(eventLabel),
                EventSource = parse.GetValue(eventSource),
                EventReason = parse.GetValue(eventReason),
                AllowedCommands = parse.GetValue(allow) ?? [],
                WebFetch = tools.Contains("WebFetch"),
                WebSearch = tools.Contains("WebSearch"),
                WebHosts = parse.GetValue(webHost) ?? [],
            }, ct).ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Added schedule {added.Id}: {added.When}, off.").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return command;
    }

    private static Option<int?> EveryOption() =>
        new("--every") { Description = $"Repeat every this many minutes ({ScheduleKinds.MinEveryMinutes} to {ScheduleKinds.MaxEveryMinutes}) instead of at a time of day. Not with --at, --on-event or --date." };

    private static void CheckEvery(int? every, string? at, string? onEvent, string? date)
    {
        if (every is not { } minutes)
        {
            return;
        }

        if (minutes is < ScheduleKinds.MinEveryMinutes or > ScheduleKinds.MaxEveryMinutes)
        {
            throw new UsageException($"--every is {ScheduleKinds.MinEveryMinutes} to {ScheduleKinds.MaxEveryMinutes} minutes, not {minutes}.");
        }

        if (at is not null)
        {
            throw new UsageException("--every and --at are mutually exclusive: give an interval or a time of day, not both.");
        }

        if (onEvent is not null)
        {
            throw new UsageException("--every cannot be combined with --on-event.");
        }

        if (date is not null)
        {
            throw new UsageException("--every cannot be combined with --date.");
        }
    }

    private static Command Update(ProjectOptions options, CliContext context)
    {
        var id = new Argument<string>("id") { Description = "The schedule's id." };
        var at = new Option<string?>("--at") { Description = "New time of day, HH:mm. Switches an interval schedule back to a time of day." };
        var every = EveryOption();
        var repeat = new Option<string?>("--repeat") { Description = "daily, weekdays or days such as mon,wed. With --at." };
        var command = new Command("update", "Change when a prompt schedule runs: --every <minutes>, or --at HH:mm with --repeat. An enabled schedule gets its job installed again.") { id, at, every, repeat };
        command.SetAction(async (parse, ct) =>
        {
            var jobs = Jobs(options, parse, context);
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var current = new PromptScheduleStore(workspace, project.Key).Get(parse.GetRequiredValue(id))
                ?? throw new UsageException($"There is no schedule \"{parse.GetRequiredValue(id)}\" in project {project.Key}.");
            var everyValue = parse.GetValue(every);
            var atValue = parse.GetValue(at);
            CheckEvery(everyValue, atValue, current.EventKind, current.Date);
            if (everyValue is null && atValue is null && parse.GetValue(repeat) is null)
            {
                throw new UsageException("Give --every <minutes> or --at HH:mm.");
            }

            var changed = everyValue is { } minutes
                ? current with { EveryMinutes = minutes, Repeat = parse.GetValue(repeat) ?? current.Repeat }
                : current with { EveryMinutes = null, At = atValue ?? current.At, Repeat = parse.GetValue(repeat) ?? current.Repeat };
            var updated = await jobs.UpdateAsync(changed, ct).ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Updated schedule {updated.Id}: {updated.When}{(updated.Enabled ? string.Empty : ", off")}.").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return command;
    }

    private const string PassEnvWarning = "These variables can give the schedule's agent, everything it starts (dotnet build and dotnet test of repository code included, and the MCP servers of .mcp.json) and the repository code it builds or runs access to the login keyring and the user's session bus, with all their secrets. Set them only for a schedule whose prompt and repository you trust. They pass only what Autopilot itself has: a run started by cron gets a variable only when the crontab sets it. Not allowed on a schedule with an event trigger. Other agents and the gate's build and test commands never get them.";

    /// <summary>
    /// <c>schedule pass-env &lt;id&gt; NAME...</c> sets the environment variables only this schedule's agent run gets (ADR 0334);
    /// <c>--clear</c> empties the list. Names only. A person runs it: no scheduled run may call it.
    /// </summary>
    private static Command PassEnv(ProjectOptions options, CliContext context)
    {
        var id = new Argument<string>("id") { Description = "The schedule's id." };
        var names = new Argument<string[]>("names") { Description = "Variable names to pass, for example DBUS_SESSION_BUS_ADDRESS XDG_RUNTIME_DIR. Replaces the list.", Arity = ArgumentArity.ZeroOrMore };
        var clear = new Option<bool>("--clear") { Description = "Remove every variable: the run gets the same environment as before." };
        var command = new Command("pass-env", "Set or clear the environment variables only this schedule's agent run gets. " + PassEnvWarning) { id, names, clear };
        command.SetAction(async (parse, ct) =>
        {
            var given = parse.GetValue(names) ?? [];
            if (parse.GetValue(clear) == given.Length > 0)
            {
                throw new UsageException("Give the variable names to pass, or --clear to remove them, not both.");
            }

            var jobs = Jobs(options, parse, context);
            var target = options.Resolve(parse);
            var (project, workspace) = target.RequireRegistered();
            var current = new PromptScheduleStore(workspace, project.Key).Get(parse.GetRequiredValue(id))
                ?? throw new UsageException($"There is no schedule \"{parse.GetRequiredValue(id)}\" in project {project.Key}.");
            var keyVariable = RunnerKinds.KeyVariable(new ProjectSettingsService(target.RepoRoot, target.DataFolder).Read().Config);
            var updated = await jobs.UpdateAsync(current with { PassEnvironment = PromptScheduleStore.CleanPassEnvironment(given, keyVariable) }, ct).ConfigureAwait(false);
            if (updated.PassEnvironment.Count == 0)
            {
                await context.Out.WriteLineAsync($"Schedule {updated.Id} passes no extra environment variables.").ConfigureAwait(false);
            }
            else
            {
                await context.Out.WriteLineAsync($"Schedule {updated.Id} passes: {string.Join(", ", updated.PassEnvironment)}. {PassEnvWarning}").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command List(ProjectOptions options, CliContext context)
    {
        var command = new Command("list", "List the prompt schedules of the project.");
        command.SetAction(async (parse, _) =>
        {
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var store = new PromptScheduleStore(workspace, project.Key);
            var schedules = store.List();
            if (schedules.Count == 0)
            {
                await context.Out.WriteLineAsync("No prompt schedules. Add one with 'schedule add'.").ConfigureAwait(false);
            }

            foreach (var s in schedules)
            {
                var last = store.Runs(s.Id, 1).FirstOrDefault();
                var lastText = last is null ? "never run" : $"last {last.State}{(last.NeedsLook ? " (needs a look)" : string.Empty)} {Local(last.StartedAt)}";
                await context.Out.WriteLineAsync($"{s.Id,-28} {(s.Enabled ? "on " : "off")}  {s.When,-20} {lastText}  {s.Name}").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        return command;
    }

    public static async Task<int> ShowAsync(string id, ProjectOptions options, System.CommandLine.ParseResult parse, CliContext context)
    {
        var (project, workspace) = options.Resolve(parse).RequireRegistered();
        var store = new PromptScheduleStore(workspace, project.Key);
        if (store.Get(id) is not { } s)
        {
            await context.Error.WriteLineAsync($"There is no schedule \"{id}\" in project {project.Key}.").ConfigureAwait(false);
            return ExitCodes.Failure;
        }

        await context.Out.WriteLineAsync($"{s.Id}  {s.Name}  ({(s.Enabled ? "on" : "off")})").ConfigureAwait(false);
        await context.Out.WriteLineAsync($"  when: {s.When}; time limit {s.TimeLimitMinutes} min; model {s.Model ?? "the project's default"}").ConfigureAwait(false);
        if (s.ImportedFrom is not null)
        {
            await context.Out.WriteLineAsync($"  imported from the Claude app task {s.ImportedFrom}").ConfigureAwait(false);
        }

        if (s.AllowedCommands.Count > 0)
        {
            await context.Out.WriteLineAsync($"  extra commands: {string.Join(", ", s.AllowedCommands)}").ConfigureAwait(false);
        }

        if (s.PassEnvironment.Count > 0)
        {
            await context.Out.WriteLineAsync($"  passes environment variables: {string.Join(", ", s.PassEnvironment)} (names only)").ConfigureAwait(false);
        }

        if (store.Runs(s.Id, 1).FirstOrDefault() is { } latest
            && PromptRunRules.EnvironmentHint(s, latest.Summary, PromptRunRules.ReadLogStart(latest.LogPath)) is { } hint)
        {
            await context.Out.WriteLineAsync($"  hint: {hint}").ConfigureAwait(false);
        }

        if (s.WebFetch || s.WebSearch)
        {
            var tools = string.Join(", ", new[] { s.WebFetch ? "WebFetch" : null, s.WebSearch ? "WebSearch" : null }.OfType<string>());
            await context.Out.WriteLineAsync($"  web tools: {tools}{(s.WebFetch ? $"; WebFetch hosts: {string.Join(", ", s.WebHosts)}" : string.Empty)}").ConfigureAwait(false);
        }

        await context.Out.WriteLineAsync($"  prompt: {PromptRunRules.FirstLine(s.Prompt)}").ConfigureAwait(false);
        var runs = store.Runs(s.Id);
        await context.Out.WriteLineAsync(runs.Count == 0 ? "  runs: none yet" : $"  runs ({runs.Count}, newest first):").ConfigureAwait(false);
        foreach (var run in runs)
        {
            var cost = run.CostUsd is { } c ? "$" + c.ToString("0.00", CultureInfo.InvariantCulture) : "-";
            await context.Out.WriteLineAsync(
                $"    #{run.Id} {run.State,-8} {Local(run.StartedAt)}  {cost,6}  {(run.NeedsLook ? "needs a look  " : string.Empty)}{PromptRunRules.FirstLine(run.Summary)}").ConfigureAwait(false);
        }

        return ExitCodes.Ok;
    }

    public static async Task<int> RemoveAsync(string id, ProjectOptions options, System.CommandLine.ParseResult parse, CliContext context)
    {
        var (project, workspace) = options.Resolve(parse).RequireRegistered();
        var jobs = new PromptScheduleJobs(new PromptScheduleStore(workspace, project.Key), BackendCommands.SchedulerFor(context), project.Key, BackendCommands.ProgramCommandLine(context, project.Key, workspace), JobDefaults.WorkingDirectory(workspace));
        var removed = await jobs.RemoveScheduleAsync(id, default).ConfigureAwait(false);
        await (removed ? context.Out : context.Error).WriteLineAsync(removed ? $"Removed schedule {id} and its runs." : $"There is no schedule \"{id}\" in project {project.Key}.").ConfigureAwait(false);
        if (jobs.RemoveNote is { } note)
        {
            await context.Error.WriteLineAsync(note).ConfigureAwait(false);
        }

        return removed ? ExitCodes.Ok : ExitCodes.Failure;
    }

    private static Command Run(ProjectOptions options, CliContext context)
    {
        var id = new Argument<string>("id") { Description = "The schedule's id." };
        var scheduled = new Option<bool>("--scheduled") { Description = "Marks a run started by the operating system's scheduler.", Hidden = true };
        var command = new Command("run", "Run a prompt schedule now: one headless agent run in the repository folder.") { id, scheduled };
        command.SetAction(async (parse, ct) =>
        {
            var isScheduled = parse.GetValue(scheduled);
            var scheduleId = parse.GetRequiredValue(id);
            ProjectTarget target;
            Autopilot.Core.Workspace.Workspace workspace;
            ProjectRecord project;
            PromptScheduleStore store;
            PromptSchedule? found;
            try
            {
                target = options.Resolve(parse);
                (project, workspace) = target.RequireRegistered();
                store = new PromptScheduleStore(workspace, project.Key);
                found = store.Get(scheduleId);
            }
            catch (Exception ex) when (isScheduled && ex is not OperationCanceledException)
            {
                // The run cannot even open the workspace (it is newer than this build). No run can be recorded, so leave a file.
                ScheduleFailureMarkers.Write(Autopilot.Core.Workspace.Workspace.ResolveRoot(parse.GetValue(options.Workspace)),
                    parse.GetValue(options.Project) ?? string.Empty, scheduleId, new ScheduleFailure(TimeProvider.System.GetUtcNow(), AppVersion.Current().Display, ex.Message));
                throw;
            }

            if (found is not { } schedule)
            {
                await context.Error.WriteLineAsync($"There is no schedule \"{scheduleId}\" in project {project.Key}.").ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            ScheduledPromptRunner runner;
            try
            {
                runner = CreateRunner(context, target, project.Key, workspace, store, TimeSpan.FromMinutes(schedule.TimeLimitMinutes));
            }
            catch (ConfigException ex)
            {
                if (isScheduled)
                {
                    ScheduleFailureMarkers.Write(workspace.Root, project.Key, scheduleId, new ScheduleFailure(TimeProvider.System.GetUtcNow(), AppVersion.Current().Display, ex.Message));
                }

                await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            // From here the run records itself (and its failure) in the database.
            ScheduleFailureMarkers.Clear(workspace.Root, project.Key, scheduleId);
            var outcome = await runner.RunAsync(schedule, isScheduled, ct).ConfigureAwait(false);
            await context.Out.WriteLineAsync(outcome.Line).ConfigureAwait(false);
            return ExitCodeOf(outcome, isScheduled);
        });
        return command;
    }

    /// <summary>The runner of scheduled prompts. The time limit is enforced by the runner; the Claude Code runner's own timeout only has to be later.</summary>
    private static ScheduledPromptRunner CreateRunner(CliContext context, ProjectTarget target, string projectKey, Autopilot.Core.Workspace.Workspace workspace, PromptScheduleStore store, TimeSpan limit)
    {
        var config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
        var agent = ProjectServices.CreateRunner(context, config, target.RepoRoot, target.DataFolder, workspace,
            ProjectServices.RunnerOptions(context, config, workspace) with { Timeout = limit + TimeSpan.FromMinutes(2) });
        return new ScheduledPromptRunner(store, agent, target.RepoRoot, Path.Combine(workspace.ProjectFolder(projectKey), "schedule-runs"), config.Roles.Implementer.AllowedCommands,
            buildFolder: AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), projectKey: projectKey, workspaceRoot: workspace.Root,
            readOnlyFolders: [Path.GetFullPath(Autopilot.Core.Local.ProjectPaths.OutFolder(target.RepoRoot, target.DataFolder))],
            builtIn: (schedule, token) => schedule.Kind switch
            {
                ScheduleKinds.GithubIntake => GithubIntakeAutomationHost.RunAsync(context, target, token),
                ScheduleKinds.AdoIntake => AdoIntakeAutomationHost.RunAsync(context, target, token),
                ScheduleKinds.HttpIntake => HttpIntakeAutomationHost.RunAsync(context, target, token),
                ScheduleKinds.SourceWriteBack =>SourceWriteBackAutomationHost.RunAsync(context, target, token),
                _ => Task.FromResult(new BuiltInResult(false, $"Unknown built-in automation {schedule.Kind}.")),
            },
            projectMcp: config.Mcp, allowedUrlHosts: config.AllowedUrlHosts, knowledgeFolder: config.Kb?.Folder, dataFolder: workspace.ProjectFolder(projectKey),
            apiKeyVariable: RunnerKinds.KeyVariable(config));
    }

    /// <summary>
    /// <c>schedule tick</c>: starts the automations whose event happened (a task got a label, a pool run finished, a task's run
    /// failed). Each event fires an automation once. The UI process starts it when an event is due; the OS scheduler can call it
    /// every 15 minutes too.
    /// </summary>
    private static Command Tick(ProjectOptions options, CliContext context)
    {
        var command = new Command("tick", "Close the tasks released to the base branch (no agent run), then run the event automations whose event happened and has not fired yet.");
        command.SetAction(async (parse, ct) =>
        {
            var target = options.Resolve(parse);
            var (project, workspace) = target.RequireRegistered();

            // ADR 0110, section 4: the released check runs on every tick, in our own code, with no agent run.
            await ReleasedCheckHost.RunAsync(context, target, force: false, ct).ConfigureAwait(false);
            await DeployedCheckHost.RunAsync(context, target, ct).ConfigureAwait(false);
            await VerifyCheckHost.RunAsync(context, target, ct).ConfigureAwait(false);
            var store = new PromptScheduleStore(workspace, project.Key);
            var source = context.ScheduleEvents ?? new WorkspaceScheduleEventSource(workspace, project.Key);
            if (new ScheduleTicker(store, null, source).Due().Count == 0)
            {
                await context.Out.WriteLineAsync("No event is waiting for an automation.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            var limit = TimeSpan.FromMinutes(store.List().Where(s => s.IsEvent).Select(s => s.TimeLimitMinutes).DefaultIfEmpty(PromptSchedule.DefaultTimeLimitMinutes).Max());
            ScheduledPromptRunner runner;
            try
            {
                runner = CreateRunner(context, target, project.Key, workspace, store, limit);
            }
            catch (ConfigException ex)
            {
                await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            var outcomes = await new ScheduleTicker(store, runner, source).TickAsync(ct).ConfigureAwait(false);
            foreach (var outcome in outcomes)
            {
                await context.Out.WriteLineAsync(outcome.Line).ConfigureAwait(false);
            }

            return outcomes.All(o => o.Succeeded) ? ExitCodes.Ok : ExitCodes.Failure;
        });
        return command;
    }

    /// <summary>
    /// Not due, or already running (by the OS scheduler or by hand): 0, as the item asks. A failed run is 1.
    /// </summary>
    internal static int ExitCodeOf(PromptRunOutcome outcome, bool scheduled)
    {
        if (outcome.NotDue || outcome.AlreadyRunning || outcome.AlreadyRan)
        {
            return ExitCodes.Ok;
        }

        return outcome.Succeeded ? ExitCodes.Ok : ExitCodes.Failure;
    }

    private static string Local(DateTimeOffset at) => at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
