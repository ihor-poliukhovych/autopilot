using System.CommandLine;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Intake;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;

namespace Autopilot.Cli.Commands;

/// <summary>
/// <c>autopilot task add|list|show|comment|close|reopen|label|check|import-files</c>: the tasks of a registered project,
/// kept in the workspace. Each command parses arguments and prints; the work is in <see cref="LocalTaskService"/>.
/// </summary>
public static class TaskCommand
{
    private static readonly JsonSerializerOptions Json = Autopilot.Core.SharedFormats.IndentedWebJson;

    public static Command Create(ProjectOptions options, CliContext context) => new("task", "Write and manage a project's tasks inside Autopilot (no tracker needed). Needs a registered project.")
    {
        CreateAdd(options, context),
        CreateList(options, context),
        CreateShow(options, context),
        CreateComment(options, context),
        TaskAnswerCommand.Create(options, context),
        CreateUpdate(options, context),
        CreateState(options, context, "close", "Close a task.", close: true),
        CreateState(options, context, "reopen", "Reopen a closed task.", close: false),
        CreateLabel(options, context),
        CreateCloseMerged(options, context),
        CreateImportFiles(options, context),
        CreateGoalCheck(options, context),
        CreateUpsert(options, context),
        CreateFind(options, context),
    };

    // The goal check of a task (D-071): a command a person stores; Autopilot runs it and only its exit code counts.
    private static Command CreateGoalCheck(ProjectOptions options, CliContext context)
    {
        var json = JsonOption();

        var setId = IdArgument();
        var commandText = new Argument<string>("command") { Description = "The command line to run in the task's worktree. It must be allowed by the implementer's shell policy." };
        var rounds = new Option<int?>("--rounds") { Description = $"Most checks, one fix round between two (default {GoalCheckLimits.DefaultRounds}, at most {GoalCheckLimits.CeilingRounds})." };
        var minutes = new Option<int?>("--minutes") { Description = $"Most minutes for the whole loop (default {GoalCheckLimits.DefaultMinutes}, at most {GoalCheckLimits.CeilingMinutes})." };
        var spend = new Option<decimal?>("--spend") { Description = $"Most USD the fix rounds may cost (default {GoalCheckLimits.DefaultSpendUsd}, at most {GoalCheckLimits.CeilingSpendUsd})." };
        var set = new Command("set", "Store the goal check of a task. Replaces an earlier one.") { setId, commandText, rounds, minutes, spend, json };
        set.SetAction(async (parse, _) =>
        {
            var number = Resolve(options, parse, parse.GetRequiredValue(setId));
            var target = options.Resolve(parse);
            var service = Service(options, parse);
            if (service.Get(number) is null)
            {
                throw new UsageException($"Task {number} does not exist.");
            }

            var text = parse.GetRequiredValue(commandText).Trim();
            AutopilotConfig config;
            try
            {
                config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
            }
            catch (ConfigException ex)
            {
                throw new UsageException(ex.Message);
            }

            var decision = GoalCheckPolicy.Evaluate(config, text);
            if (!decision.Allowed)
            {
                throw new UsageException($"The goal check command is not allowed: {decision.Reason}");
            }

            var who = LocalTaskService.DefaultAuthor();
            var check = service.GoalChecks.Set(number, text, parse.GetValue(rounds), parse.GetValue(minutes), parse.GetValue(spend), who, TimeProvider.System.GetUtcNow());
            service.AppendHistory(number, LocalTaskService.HistoryKind.Updated, $"Goal check set by {who}.", GoalCheckText(check));
            await Print(context, parse.GetValue(json) ? JsonSerializer.Serialize(check, Json) : $"Task {number} goal check: {GoalCheckText(check)}").ConfigureAwait(false);
            return ExitCodes.Ok;
        });

        var showId = IdArgument();
        var show = new Command("show", "Show the goal check of a task.") { showId, json };
        show.SetAction(async (parse, _) =>
        {
            var number = Resolve(options, parse, parse.GetRequiredValue(showId));
            var check = Service(options, parse).GoalChecks.Get(number);
            await Print(context, parse.GetValue(json) ? JsonSerializer.Serialize(check, Json) : check is null ? $"Task {number} has no goal check." : $"Task {number} goal check: {GoalCheckText(check)}").ConfigureAwait(false);
            return ExitCodes.Ok;
        });

        var clearId = IdArgument();
        var clear = new Command("clear", "Remove the goal check of a task.") { clearId };
        clear.SetAction(async (parse, _) =>
        {
            var number = Resolve(options, parse, parse.GetRequiredValue(clearId));
            var service = Service(options, parse);
            var removed = service.GoalChecks.Clear(number);
            if (removed)
            {
                service.AppendHistory(number, LocalTaskService.HistoryKind.Updated, $"Goal check removed by {LocalTaskService.DefaultAuthor()}.");
            }

            await Print(context, removed ? $"Task {number} goal check removed." : $"Task {number} has no goal check.").ConfigureAwait(false);
            return ExitCodes.Ok;
        });

        return new Command("check", "The goal check of a task: Autopilot runs a command you store and keeps fixing until its exit code is 0, within caps.") { set, show, clear };
    }

    private static string GoalCheckText(GoalCheck check) =>
        $"{check.Command} (up to {check.MaxRounds} checks, {check.MaxMinutes} minutes, ${check.MaxSpendUsd.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} for fix rounds; set by {check.SetBy})";

    private static Command CreateFind(ProjectOptions options, CliContext context)
    {
        var external = new Option<string>("--external") { Description = "The task's id in the other system, <system>:<id>.", Required = true };
        var json = JsonOption();
        var command = new Command("find", "Find the task with an external id. Prints its number and state; exits non-zero when none matches.") { external, json };
        command.SetAction(async (parse, _) =>
        {
            string id;
            try
            {
                id = LocalTaskService.RequireExternalId(parse.GetRequiredValue(external));
            }
            catch (Autopilot.Core.Workspace.WorkspaceException ex)
            {
                throw new UsageException(ex.Message);
            }

            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var task = new LocalTaskService(workspace, project.Key).FindByExternalId(id)
                ?? throw new UsageException($"No task has the external id {id}.");
            await Print(context, parse.GetValue(json)
                ? JsonSerializer.Serialize(TaskView.Build(workspace, project.Key, [task])[0], Json)
                : $"{task.Number} {task.State}").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command CreateUpsert(ProjectOptions options, CliContext context)
    {
        var external = new Option<string?>("--external") { Description = "The task's id in the other system, <system>:<id>, such as jira:ABC-12. Required unless --from-json carries it." };
        var title = new Option<string?>("--title") { Description = "The title. Required unless --from-json carries it." };
        var fromJson = new Option<string?>("--from-json") { Description = "Read the whole task from a JSON file ('-' reads standard input): {\"external\", \"title\", \"body\", \"labels\", \"state\"}. Options given on the command line win." };
        var bodyFile = new Option<string?>("--body-file") { Description = "Read the description from a file ('-' reads standard input). Left out: the body stays." };
        var label = new Option<string[]>("--label") { Description = "A label. Repeat or separate with commas. Left out: the labels stay.", AllowMultipleArgumentsPerToken = true };
        var state = new Option<string?>("--state") { Description = "open or closed. Left out: the state stays (open for a new task)." };
        var command = new Command("upsert", "Create the task with this external id, or update it. Safe to repeat: the same call changes nothing.") { external, title, bodyFile, label, state, fromJson };
        command.SetAction(async (parse, ct) =>
        {
            var jsonFile = parse.GetValue(fromJson);
            var spec = jsonFile is null ? null : await ReadTaskJson(context, jsonFile, ct).ConfigureAwait(false);
            var externalValue = parse.GetValue(external) ?? spec?.External
                ?? throw new UsageException("--external is required (or an \"external\" field in --from-json).");
            var titleValue = parse.GetValue(title) ?? spec?.Title
                ?? throw new UsageException("--title is required (or a \"title\" field in --from-json).");
            if (string.IsNullOrWhiteSpace(titleValue))
            {
                throw new UsageException("The title must not be empty.");
            }

            string id;
            try
            {
                id = LocalTaskService.RequireExternalId(externalValue);
            }
            catch (Autopilot.Core.Workspace.WorkspaceException ex)
            {
                throw new UsageException(ex.Message);
            }

            var wanted = parse.GetValue(state) ?? spec?.State;
            bool? closed = wanted switch
            {
                null => null,
                "open" => false,
                "closed" => true,
                _ => throw new UsageException($"--state must be open or closed, not \"{wanted}\"."),
            };
            var file = parse.GetValue(bodyFile);
            string? text = spec?.Body?.Trim();
            if (file is not null)
            {
                if (file == "-" && jsonFile == "-")
                {
                    throw new UsageException("Standard input can carry only one of --from-json and --body-file.");
                }

                if (file != "-" && !File.Exists(file))
                {
                    throw new UsageException($"The body file {file} does not exist.");
                }

                text = (file == "-" ? await context.In.ReadToEndAsync(ct).ConfigureAwait(false) : await File.ReadAllTextAsync(file, ct).ConfigureAwait(false)).Trim();
            }

            var labels = parse.GetValue(label);
            string[]? chosen = labels is { Length: > 0 } ? labels : spec?.Labels;
            var (task, outcome) = Service(options, parse).Upsert(id, titleValue, text, chosen is { Length: > 0 } ? chosen : null, closed);
            var verb = outcome switch { ImportOutcome.Created => "Created", ImportOutcome.Updated => "Updated", _ => "Unchanged" };
            await Print(context, $"{verb} task {task.Number}: {task.Title} ({id})").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return command;
    }

    private sealed record TaskJson(string? External, string? Title, string? Body, string[]? Labels, string? State);

    /// <summary>Reads and checks the task in a --from-json file or standard input. Nothing is written here.</summary>
    private static async Task<TaskJson> ReadTaskJson(CliContext context, string file, CancellationToken ct)
    {
        if (file != "-" && !File.Exists(file))
        {
            throw new UsageException($"The JSON file {file} does not exist.");
        }

        var text = file == "-" ? await context.In.ReadToEndAsync(ct).ConfigureAwait(false) : await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new UsageException($"--from-json is not valid JSON: {ex.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new UsageException("--from-json must be a JSON object with external, title and optional body, labels, state.");
            }

            string? Text(string name, bool required)
            {
                if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
                {
                    return required ? throw new UsageException($"--from-json is missing the required field \"{name}\".") : null;
                }

                return value.ValueKind == JsonValueKind.String ? value.GetString() : throw new UsageException($"--from-json field \"{name}\" must be a string.");
            }

            string[]? labels = null;
            if (root.TryGetProperty("labels", out var l) && l.ValueKind != JsonValueKind.Null)
            {
                labels = l.ValueKind == JsonValueKind.Array && l.EnumerateArray().All(x => x.ValueKind == JsonValueKind.String)
                    ? l.EnumerateArray().Select(x => x.GetString()!).ToArray()
                    : throw new UsageException("--from-json field \"labels\" must be an array of strings.");
            }

            return new TaskJson(Text("external", true), Text("title", true), Text("body", false), labels, Text("state", false));
        }
    }

    private static Argument<string> IdArgument() => new("id") { Description = "Task number, such as 12 or #12." };

    private static Option<bool> JsonOption() => new("--json") { Description = "Print JSON." };

    private static LocalTaskService Service(ProjectOptions options, ParseResult parse)
    {
        var (project, workspace) = options.Resolve(parse).RequireRegistered();
        return new LocalTaskService(workspace, project.Key);
    }

    // The number a person typed, as the copy's own number (a tracker id is accepted when the project asks for tracker numbers).
    private static int Resolve(ProjectOptions options, ParseResult parse, string id) => Service(options, parse).ResolveNumber(Number(id));

    private static int Number(string id) =>
        LocalTaskService.TryParseNumber(id, out var number) ? number : throw new UsageException($"\"{id}\" is not a task number. Use a number such as 12.");

    /// <summary>What happens to a comment on the copy of a tracker item: triage reads it, the tracker does not get it.</summary>
    public static string TrackerNote(string externalId) =>
        $"This task is a copy of tracker item {externalId}. The comment stays in Autopilot: triage reads it as a local answer, but it is not posted to the tracker. "
        + (int.TryParse(externalId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ado)
            ? $"To post it there (Azure DevOps): autopilot ado workitem comment {ado} --text \"...\" --yes"
            : "Post it in the tracker itself so people there see it.");

    private static Task Print(CliContext context, string text) => context.Out.WriteLineAsync(text);

    private static Option<string[]> AtOption() => new("--at") { Description = "An acceptance test. Repeat for more. Replaces the whole list." };

    private static Option<string?> AtFileOption() => new("--at-file") { Description = "Read the acceptance tests from a file, one per line. Replaces the whole list." };

    /// <summary>The AT given by --at and --at-file, or null when neither is given.</summary>
    private static async Task<List<string>?> ReadAt(string[]? at, string? file)
    {
        if ((at is null || at.Length == 0) && file is null)
        {
            return null;
        }

        var list = new List<string>(at ?? []);
        if (file is not null)
        {
            if (!File.Exists(file))
            {
                throw new UsageException($"The acceptance tests file {file} does not exist.");
            }

            var lines = await File.ReadAllLinesAsync(file).ConfigureAwait(false);
            list.AddRange(lines.Select(l => l.Trim()).Where(l => l.Length > 0));
        }

        return list;
    }

    private static Command CreateAdd(ProjectOptions options, CliContext context)
    {
        // Several words are joined with a space, so a scheduled run (no quotes in its shell commands) can give a title.
        var title = new Argument<string[]>("title") { Description = "Short title. Words after the first are joined with a space.", Arity = ArgumentArity.OneOrMore };
        var body = new Option<string?>("--body") { Description = "Description in markdown." };
        var bodyFile = new Option<string?>("--body-file") { Description = "Read the description from a file ('-' reads standard input)." };
        // One value per --label, so the words of an unquoted title after it are not taken as labels.
        var label = new Option<string[]>("--label") { Description = "A label. Repeat or separate with commas." };
        var image = new Option<string[]>("--image") { Description = $"An image file ({TaskAttachments.AllowedTypesText}) to keep with the task and add to the end of the description. Repeat for more." };
        var at = AtOption();
        var atFile = AtFileOption();
        var json = JsonOption();
        var parent = new Option<string?>("--parent") { Description = "Task number of the parent, such as 12. Without it a title like 'fix(gate): x' goes to the group of its scope (tasks.autoGroup)." };
        var command = new Command("add", "Create a task.") { title, body, bodyFile, label, image, at, atFile, parent, json };
        command.SetAction(async (parse, ct) =>
        {
            var service = Service(options, parse);
            var parentNumber = parse.GetValue(parent) is { } given ? Resolve(options, parse, given) : (int?)null;
            // Checked before anything (an image too) is stored, with the same error SetParent gives.
            if (parentNumber is { } wanted && service.Get(wanted) is null)
            {
                var (project, _) = options.Resolve(parse).RequireRegistered();
                throw new UsageException($"There is no task {wanted} in project {project.Key}.");
            }

            var text = parse.GetValue(body);
            var file = parse.GetValue(bodyFile);
            if (text is not null && file is not null)
            {
                throw new UsageException("Use either --body or --body-file, not both.");
            }

            if (file is not null)
            {
                text = file == "-" ? await context.In.ReadToEndAsync(ct).ConfigureAwait(false) : await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
            }

            text = text?.Trim();
            var images = parse.GetValue(image) ?? [];
            var sourceHttp = SourceTaskCreator.ActiveFor(service);
            if (sourceHttp is not null && images.Length > 0)
            {
                throw new UsageException($"This project takes its tasks from the task source at {sourceHttp.Url!.Trim()}, which has no place for local images. Create the task without --image.");
            }

            if (images.Length > 0)
            {
                // Every file is stored before the task is created, so a refused image leaves no half-made task.
                var lines = images.Select(path => TaskAttachments.Markdown(Path.GetFileNameWithoutExtension(path), service.Attachments.SaveFile(path))).ToList();
                text = string.Join("\n\n", new[] { text }.Where(t => !string.IsNullOrEmpty(t)).Concat(lines));
            }

            var ats = await ReadAt(parse.GetValue(at), parse.GetValue(atFile)).ConfigureAwait(false);
            if (ats is not null)
            {
                text = AcceptanceTestsSection.Compose(AcceptanceTestsSection.Parse(text).Story, ats.Select(a => a.Trim()).Where(a => a.Length > 0).ToList());
            }

            var name = string.Join(' ', parse.GetRequiredValue(title));
            if (sourceHttp is not null)
            {
                // ADR 0261: no task exists only in Autopilot. It is created in the source, or refused with the source's address.
                if (parentNumber is { } from && DerivedSecurityLabel.SourceRefusal(service.Get(from)) is { } refusal)
                {
                    throw new Autopilot.Core.Workspace.WorkspaceException(refusal);
                }

                var made = await SourceTaskCreator.CreateAsync(sourceHttp,
                    SourceTaskCreator.NewTask(name, text, parentNumber is { } p ? SourceTaskCreator.ParentOf(service.Get(p)) : null, "Created with task add."), ct).ConfigureAwait(false);
                if (parse.GetValue(label) is { Length: > 0 })
                {
                    await context.Error.WriteLineAsync("Labels are not sent to the task source, which has no field for them.").ConfigureAwait(false);
                }

                await Print(context, parse.GetValue(json)
                    ? JsonSerializer.Serialize(new { createdInSource = true, id = made.Id, url = made.Url, source = sourceHttp.Url!.Trim() }, Json)
                    : SourceTaskCreator.Describe(sourceHttp, made)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            var task = parentNumber is { } under
                ? service.AddChild(under, name, text, parse.GetValue(label))
                : service.Add(name, text, parse.GetValue(label));
            var group = task.ParentNumber is { } number && service.Get(number) is { } holder ? $" (in group #{holder.Number} {holder.Title})" : string.Empty;
            await Print(context, parse.GetValue(json) ? JsonSerializer.Serialize(task, Json) : $"Created task {task.Number}: {task.Title}{group}").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command CreateList(ProjectOptions options, CliContext context)
    {
        var all = new Option<bool>("--all") { Description = "Include closed tasks." };
        var label = new Option<string?>("--label") { Description = "Only tasks with this label." };
        var json = JsonOption();
        var command = new Command("list", "List open tasks.") { all, label, json };
        command.SetAction(async (parse, _) =>
        {
            var service = Service(options, parse);
            var tasks = service.List(parse.GetValue(all), parse.GetValue(label));
            if (parse.GetValue(json))
            {
                var (project, workspace) = options.Resolve(parse).RequireRegistered();
                await Print(context, JsonSerializer.Serialize(TaskView.Build(workspace, project.Key, tasks), Json)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            if (tasks.Count == 0)
            {
                await Print(context, "No tasks. Add one with 'autopilot task add \"title\"'.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            foreach (var t in tasks)
            {
                var labels = t.Labels.Count == 0 ? string.Empty : "  [" + string.Join(", ", t.Labels) + "]";
                await Print(context, $"{service.DisplayNumber(t),-5} {t.State,-7} {t.Title}{labels}").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command CreateShow(ProjectOptions options, CliContext context)
    {
        var id = IdArgument();
        var json = JsonOption();
        var command = new Command("show", "Show a task with its comments and history.") { id, json };
        command.SetAction(async (parse, _) =>
        {
            var number = Resolve(options, parse, parse.GetRequiredValue(id));
            var service = Service(options, parse);
            var detail = service.Show(number) ?? throw new UsageException($"There is no task {number}.");
            var references = TaskAttachments.ReferencedNames(detail.Task.Body)
                .Select(name => (Name: name, Path: service.Attachments.Find(name))).ToList();
            if (parse.GetValue(json))
            {
                var (project, workspace) = options.Resolve(parse).RequireRegistered();
                var view = TaskView.Build(workspace, project.Key, [detail.Task])[0];
                var shown = new { Task = view, detail.Comments, detail.History, Images = references.Select(r => new { r.Name, r.Path }) };
                await Print(context, JsonSerializer.Serialize(shown, Json)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            var t = detail.Task;
            await Print(context, $"#{t.Number} {t.Title}").ConfigureAwait(false);
            await Print(context, $"State: {t.State}   Labels: {(t.Labels.Count == 0 ? "-" : string.Join(", ", t.Labels))}   Author: {t.Author}   Created: {t.CreatedAt:u}").ConfigureAwait(false);
            if (t.ExternalId is not null)
            {
                await Print(context, $"External: {t.ExternalId} {t.ExternalUrl}").ConfigureAwait(false);
            }

            var story = t.UserStory;
            if (story.Length > 0)
            {
                await Print(context, string.Empty).ConfigureAwait(false);
                await Print(context, story).ConfigureAwait(false);
            }

            if (t.AcceptanceTests.Count > 0)
            {
                await Print(context, string.Empty).ConfigureAwait(false);
                await Print(context, "Acceptance tests:").ConfigureAwait(false);
                foreach (var at in t.AcceptanceTests)
                {
                    await Print(context, $"  - {at}").ConfigureAwait(false);
                }
            }

            if (t.AcceptanceTests.Count > 0)
            {
                var target = options.Resolve(parse);
                var stored = AtResultReader.ReadNewest(target.RepoRoot, t.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), target.DataFolder);
                if (stored is not null)
                {
                    await Print(context, string.Empty).ConfigureAwait(false);
                    await Print(context, "Acceptance test results:").ConfigureAwait(false);
                    if (!stored.Published)
                    {
                        var why = stored.NotPublished ? "was not published" : "was refused and not published";
                        await Print(context, $"  The last run ({stored.At.ToUniversalTime():u}) {why}. Its results:").ConfigureAwait(false);
                    }

                    foreach (var line in AtResultReader.Lines(stored.Results))
                    {
                        await Print(context, line).ConfigureAwait(false);
                    }
                }
            }

            if (references.Count > 0)
            {
                await Print(context, string.Empty).ConfigureAwait(false);
                await Print(context, "Images:").ConfigureAwait(false);
                foreach (var (name, path) in references)
                {
                    await Print(context, $"  {TaskAttachments.Scheme}{name} -> {path ?? "(the file is missing)"}").ConfigureAwait(false);
                }
            }

            if (detail.Comments.Count > 0)
            {
                await Print(context, string.Empty).ConfigureAwait(false);
                await Print(context, "Comments:").ConfigureAwait(false);
                foreach (var c in detail.Comments)
                {
                    await Print(context, $"  {c.CreatedAt:u} {c.Author}: {c.Body}").ConfigureAwait(false);
                }
            }

            await Print(context, string.Empty).ConfigureAwait(false);
            await Print(context, "History:").ConfigureAwait(false);
            foreach (var h in detail.History)
            {
                await Print(context, $"  {h.CreatedAt:u} [{h.Kind}] {h.Summary}").ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(h.Detail))
                {
                    await Print(context, "    " + h.Detail.Replace("\n", "\n    ", StringComparison.Ordinal)).ConfigureAwait(false);
                }
            }

            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command CreateComment(ProjectOptions options, CliContext context)
    {
        var id = IdArgument();
        var text = new Argument<string[]>("text") { Description = "The comment (markdown). Several words are joined with a space.", Arity = ArgumentArity.OneOrMore };
        var command = new Command("comment", "Add a comment to a task.") { id, text };
        command.SetAction(async (parse, _) =>
        {
            var number = Resolve(options, parse, parse.GetRequiredValue(id));
            var service = Service(options, parse);
            service.Comment(number, string.Join(' ', parse.GetRequiredValue(text)));
            await Print(context, $"Commented on task {number}.").ConfigureAwait(false);
            if (service.Get(number)?.ExternalId is { } external)
            {
                await Print(context, TrackerNote(external)).ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command CreateUpdate(ProjectOptions options, CliContext context)
    {
        var id = IdArgument();
        var title = new Option<string?>("--title") { Description = "The new title." };
        var description = new Option<string?>("--description") { Description = "The new description (the user story, without the acceptance tests section). The acceptance tests stay." };
        var descriptionFile = new Option<string?>("--description-file") { Description = "Read the new description from this file." };
        var by = new Option<string?>("--by") { Description = "Who makes the change, for the history line. Default: the CLI user." };
        var at = AtOption();
        var atFile = AtFileOption();
        var addAt = new Option<string[]>("--add-at") { Description = "Append one acceptance test. Repeat for more." };
        var removeAt = new Option<int[]>("--remove-at") { Description = "Remove the acceptance test with this number. Repeat for more." };
        var clearAt = new Option<bool>("--clear-at") { Description = "Remove every acceptance test." };
        var json = JsonOption();
        var command = new Command("update", "Change the title, description or acceptance tests of an existing task that is waiting or parked. Refused for a missing, merged or running task.") { id, title, description, descriptionFile, at, atFile, addAt, removeAt, clearAt, by, json };
        command.SetAction(async (parse, _) =>
        {
            var number = Resolve(options, parse, parse.GetRequiredValue(id));
            var newTitle = parse.GetValue(title);
            var newDescription = parse.GetValue(description);
            var file = parse.GetValue(descriptionFile);
            if (newDescription is not null && file is not null)
            {
                throw new UsageException("Give --description or --description-file, not both.");
            }

            if (file is not null)
            {
                if (!File.Exists(file))
                {
                    throw new UsageException($"The description file {file} does not exist.");
                }

                newDescription = await File.ReadAllTextAsync(file).ConfigureAwait(false);
            }

            var replace = await ReadAt(parse.GetValue(at), parse.GetValue(atFile)).ConfigureAwait(false);
            var adds = parse.GetValue(addAt) ?? [];
            var removes = parse.GetValue(removeAt) ?? [];
            var clear = parse.GetValue(clearAt);
            if (replace is not null && (adds.Length > 0 || removes.Length > 0 || clear))
            {
                throw new UsageException("--at and --at-file replace the whole list; do not combine them with --add-at, --remove-at or --clear-at.");
            }

            var change = new AcceptanceTestsChange { Replace = replace, Add = adds, Remove = removes, Clear = clear };
            if (newTitle is null && newDescription is null && change.IsEmpty)
            {
                throw new UsageException("Give something to change, such as --title, --description or --at.");
            }

            var task = Service(options, parse).UpdateTask(number, newTitle, parse.GetValue(by), newDescription, change);
            if (parse.GetValue(json))
            {
                var shown = new
                {
                    id = task.Number,
                    title = task.Title,
                    description = task.UserStory,
                    acceptanceTests = task.AcceptanceTests.Select((text, i) => new { number = i + 1, text, status = "open" }),
                };
                await Print(context, JsonSerializer.Serialize(shown, Json)).ConfigureAwait(false);
            }
            else
            {
                await Print(context, $"Updated task {task.Number}: {task.Title}").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command CreateState(ProjectOptions options, CliContext context, string name, string description, bool close)
    {
        var id = IdArgument();
        var command = new Command(name, description) { id };
        var pr = new Option<string?>("--pr") { Description = "The merged pull request of the task (an http or https address). It is recorded as the merge; nothing is looked up." };
        if (close)
        {
            command.Add(pr);
        }

        command.SetAction(async (parse, ct) =>
        {
            var number = Resolve(options, parse, parse.GetRequiredValue(id));
            var service = Service(options, parse);
            if (!close)
            {
                var reopened = service.Reopen(number);
                await Print(context, reopened ? $"Task {number} reopened." : $"Task {number} was already open.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            var given = parse.GetValue(pr);
            if (given is not null && !(Uri.TryCreate(given.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"))
            {
                throw new UsageException("--pr must be an absolute http or https address.");
            }

            var closer = await MergeCloserAsync(options, parse, context, service, given is null, ct).ConfigureAwait(false);
            var result = await closer.CloseWithMergeAsync(number, given?.Trim(), null, ct).ConfigureAwait(false);
            if (result.LookupSkipped is { } why)
            {
                await Print(context, $"Pull request lookup skipped: {why.TrimEnd('.')}.").ConfigureAwait(false);
            }

            await Print(context, !result.Changed ? $"Task {number} was already closed."
                : result.MergedPullRequest is { } merged ? $"Task {number} closed (merged pull request {merged})."
                : $"Task {number} closed.").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return command;
    }

    /// <summary>The closer <c>task close</c> uses (the rule of <c>task close-merged</c>). The pull request source is looked up only when asked for; a repository without git or GitHub has none.</summary>
    private static async Task<MergedTaskCloser> MergeCloserAsync(ProjectOptions options, ParseResult parse, CliContext context, LocalTaskService tasks, bool lookup, CancellationToken ct)
    {
        var target = options.Resolve(parse);
        var (project, workspace) = target.RequireRegistered();
        var config = Autopilot.Core.Config.ConfigLoader.Load(target.RepoRoot, target.DataFolder);
        var repoRoot = await Autopilot.Core.Git.GitClient.FindRepositoryRootAsync(target.RepoRoot, ct).ConfigureAwait(false) ?? target.RepoRoot;
        Autopilot.Core.Tasks.ITaskPullRequestSource? source = null;
        if (lookup)
        {
            try
            {
                source = context.PullRequests ?? await Autopilot.Core.Tasks.GhTaskPullRequests.ForRepositoryAsync(repoRoot, config.Remote, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                source = null;
            }
        }

        return new MergedTaskCloser(tasks, new Autopilot.Core.Runs.RunStore(workspace, project.Key), new Autopilot.Core.Pool.PoolStateStore(workspace, project.Key),
            new Autopilot.Core.Pool.PoolService(workspace, project.Key), new Autopilot.Core.Git.GitClient(repoRoot), config.BaseBranch, null,
            new Autopilot.Core.Intake.GitHubIssueCloseOnMerge(tasks, context.IssueCloser ?? new Autopilot.Core.Intake.GhCliIssueCloser()), () => config.Intake.Github,
            () => new Autopilot.Core.Pool.IntegrationService(workspace, project.Key, new Autopilot.Core.Git.GitClient(repoRoot), config,
                Autopilot.Core.Git.GitClient.DefaultWorktreeRoot(repoRoot)).Info().FinalPrUrl,
            source, Autopilot.Core.Tasks.ReleasedDetailsReader.Resolver(tasks, target.RepoRoot, target.DataFolder, new Autopilot.Core.Git.GitClient(repoRoot)), naming: config,
            releaseBranch: MergedTaskCloser.ReleaseBranchLookup(config, repoRoot));
    }

    private static Command CreateCloseMerged(ProjectOptions options, CliContext context)
    {
        var dryRun = new Option<bool>("--dry-run") { Description = "List the tasks that would be closed and change nothing." };
        var yes = new Option<bool>("--yes") { Description = "Close them." };
        var command = new Command("close-merged", "Close the open tasks whose work is already in the base branch (gate passed) or whose pull request (found by the title number, the task branch or the task title) was merged into it (and none is open); never a parked, queued or running task.") { dryRun, yes };
        command.SetAction(async (parse, ct) =>
        {
            if (parse.GetValue(dryRun) == parse.GetValue(yes))
            {
                throw new UsageException("Give exactly one of --dry-run and --yes.");
            }

            var target = options.Resolve(parse);
            var (project, workspace) = target.RequireRegistered();
            var tasks = new LocalTaskService(workspace, project.Key);
            var config = Autopilot.Core.Config.ConfigLoader.Load(target.RepoRoot, target.DataFolder);
            var repoRoot = await Autopilot.Core.Git.GitClient.FindRepositoryRootAsync(target.RepoRoot, ct).ConfigureAwait(false)
                ?? throw new UsageException($"{target.RepoRoot} is not in a git repository.");
            var closer = new MergedTaskCloser(tasks, new Autopilot.Core.Runs.RunStore(workspace, project.Key), new Autopilot.Core.Pool.PoolStateStore(workspace, project.Key),
                new Autopilot.Core.Pool.PoolService(workspace, project.Key), new Autopilot.Core.Git.GitClient(repoRoot), config.BaseBranch, null,
                new Autopilot.Core.Intake.GitHubIssueCloseOnMerge(tasks, new Autopilot.Core.Intake.GhCliIssueCloser()), () => config.Intake.Github,
                () => new Autopilot.Core.Pool.IntegrationService(workspace, project.Key, new Autopilot.Core.Git.GitClient(repoRoot), config,
                    Autopilot.Core.Git.GitClient.DefaultWorktreeRoot(repoRoot)).Info().FinalPrUrl,
                await Autopilot.Core.Tasks.GhTaskPullRequests.ForRepositoryAsync(repoRoot, config.Remote, ct).ConfigureAwait(false),
                Autopilot.Core.Tasks.ReleasedDetailsReader.Resolver(tasks, target.RepoRoot, target.DataFolder, new Autopilot.Core.Git.GitClient(repoRoot)), config.Remote, config,
                releaseBranch: MergedTaskCloser.ReleaseBranchLookup(config, repoRoot));
            var found = await closer.FindAsync(ct).ConfigureAwait(false);
            if (closer.PullRequestNote is { } note)
            {
                await Print(context, note).ConfigureAwait(false);
            }

            foreach (var task in found)
            {
                await Print(context, task.PullRequestUrl is { } pr
                    ? $"#{task.Number} {task.Title} (merged pull request {pr})"
                    : $"#{task.Number} {task.Title} ({task.Branch})").ConfigureAwait(false);
            }

            if (parse.GetValue(dryRun))
            {
                await Print(context, $"{found.Count} task(s) are already in {config.BaseBranch}. Run with --yes to close them.").ConfigureAwait(false);
            }
            else
            {
                await Print(context, $"Closed {await closer.CloseAsync(found, ct).ConfigureAwait(false)} task(s).").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command CreateLabel(ProjectOptions options, CliContext context)
    {
        var id = IdArgument();
        var add = new Option<string[]>("--add") { Description = "Labels to add. Repeat or separate with commas.", AllowMultipleArgumentsPerToken = true };
        var remove = new Option<string[]>("--remove") { Description = "Labels to remove.", AllowMultipleArgumentsPerToken = true };
        var json = JsonOption();
        var command = new Command("label", "Add or remove labels on a task. The pool honours depends-on:N. N is the Autopilot task number when the project's tasks are local (also for tasks imported from GitHub) and the tracker id when the work item source is a tracker; a sync keeps depends-on labels on a copy, other labels of a tracker copy follow the tracker.") { id, add, remove, json };
        command.SetAction(async (parse, _) =>
        {
            var number = Resolve(options, parse, parse.GetRequiredValue(id));
            var toAdd = parse.GetValue(add);
            var toRemove = parse.GetValue(remove);
            if ((toAdd is null || toAdd.Length == 0) && (toRemove is null || toRemove.Length == 0))
            {
                throw new UsageException("Give --add and/or --remove.");
            }

            var service = Service(options, parse);
            var trackerSource = options.Resolve(parse).RequireRegistered().Project.TaskSource != Autopilot.Core.Workspace.ProjectRegistry.LocalSource;
            foreach (var warning in TrackerLabelWarnings(service, trackerSource, number, toAdd))
            {
                await context.Error.WriteLineAsync(warning).ConfigureAwait(false);
            }

            var labels = service.ChangeLabels(number, toAdd, toRemove);
            await Print(context, parse.GetValue(json) ? JsonSerializer.Serialize(labels, Json) : $"Task {number} labels: {(labels.Count == 0 ? "(none)" : string.Join(", ", labels))}").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return command;
    }

    // A copy of a tracker task (it has an external id) keeps only depends-on labels through a sync; the tracker owns the rest.
    // The label is still added (the pool reads depends-on), but a person is told what the next import does to it.
    // The pool reads the tracker id in depends-on only when the project's work item source is a tracker; with local tasks
    // (also those imported from GitHub) it reads the task number.
    private static IEnumerable<string> TrackerLabelWarnings(LocalTaskService service, bool trackerSource, int number, string[]? added)
    {
        if (service.Get(number) is not { ExternalId: not null } task)
        {
            yield break;
        }

        // The GitHub intake owns no labels of its copy: a later import does not replace them.
        var replacedByImport = !task.ExternalId.StartsWith("github:", StringComparison.OrdinalIgnoreCase);
        foreach (var label in (added ?? []).SelectMany(a => a.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            if (!label.StartsWith(DependencyLinks.LabelPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (replacedByImport)
                {
                    yield return $"Warning: task {number} is a copy of tracker item {task.ExternalId}. The label '{label}' follows the tracker and the next import removes it. Add it as a tag in the tracker instead.";
                }

                continue;
            }

            var id = label[DependencyLinks.LabelPrefix.Length..].Trim();
            var source = trackerSource ? "tracker" : Autopilot.Core.Workspace.ProjectRegistry.LocalSource;
            var resolved = DependencyIds.Resolve(source, service, id);
            var instead = resolved is null ? DependencyIds.Alternative(source, service, id) : null;
            var hint = instead is null ? "" : $" Write '{DependencyLinks.Label(instead)}' instead.";
            if (!trackerSource)
            {
                if (resolved is null)
                {
                    yield return $"Warning: there is no task {id}, so the pool cannot wait for it. In '{label}' the id is an Autopilot task number.{hint}";
                }

                continue;
            }

            yield return $"Note: in '{label}' the id {id} is the tracker id (the work item id), not an Autopilot task number.";
            if (resolved is null)
            {
                yield return $"Warning: no imported task has the tracker id {id}, so the pool cannot wait for it.{hint}";
            }
        }
    }

    private static bool HasTaskFiles(string dataFolder) =>
        Directory.Exists(Path.Combine(dataFolder, "tasks")) && Directory.EnumerateFiles(Path.Combine(dataFolder, "tasks"), "*.md").Any();

    private static Command CreateImportFiles(ProjectOptions options, CliContext context)
    {
        var from = new Option<string?>("--from") { Description = "A repository folder whose .autopilot/tasks/ to read. Default: the task files in the project's workspace folder, else the project's repository." };
        var command = new Command("import-files", "Load task files (.autopilot/tasks/*.md) into the project's tasks. Safe to repeat: a file already imported is updated, not duplicated.") { from };
        command.SetAction(async (parse, ct) =>
        {
            var target = options.Resolve(parse);
            var (project, workspace) = target.RequireRegistered();
            // Default: the task files in the project's workspace folder when there are some, else the repository's .autopilot/tasks.
            var files = parse.GetValue(from) is { } given
                ? new LocalWorkItemSource(CliApp.ResolveProject(given))
                : new LocalWorkItemSource(target.RepoRoot, HasTaskFiles(workspace.ProjectFolder(project.Key)) ? workspace.ProjectFolder(project.Key) : null);
            var sync = new TaskSyncService(new LocalTaskService(workspace, project.Key), new FileTaskTracker(files));
            var report = await sync.ImportAsync(ct).ConfigureAwait(false);
            await Print(context, $"Imported from {files.TasksFolder}: {report.Created} new, {report.Updated} updated, {report.Unchanged} unchanged.").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return command;
    }
}
