using Autopilot.Core.Onboarding;
using System.CommandLine;
using System.Text.Json;
using Autopilot.Core.Analysis;
using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Workspace;

namespace Autopilot.Cli.Commands;

/// <summary><c>autopilot project add|list|show|remove|import-local</c>: the project registry in the workspace.</summary>
public static class ProjectCommand
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static Command Create(ProjectOptions options, CliContext context)
    {
        var command = new Command("project", "Register projects in the workspace. Settings, tasks and run output live there, never in the repository.")
        {
            CreateAdd(options, context),
            CreateAnalyze(context),
            CreateList(options, context),
            CreateShow(options, context),
            CreateRemove(options, context),
            CreateRename(options, context),
            CreateImportLocal(options, context),
            CreateSetup(options, context),
        };
        return command;
    }

    private static Command CreateSetup(ProjectOptions options, CliContext context)
    {
        var key = new Argument<string>("key") { Description = "The project key." };
        var undo = new Option<bool>("--undo") { Description = "Put back what the last auto setup changed (values a person changed since stay)." };
        var command = new Command("setup", "Analyze the repository again and set what it already says: naming from the git history and the repository's instructions, and whether the agent reads the repository's rule files. Prints what was set and why, and what a person must still decide.") { key, undo };
        command.SetAction(async (parse, ct) =>
        {
            var registry = new ProjectRegistry(options.OpenWorkspace(parse));
            var projectKey = parse.GetRequiredValue(key);
            try
            {
                if (parse.GetValue(undo))
                {
                    ProjectAutoSetupRunner.Undo(registry, projectKey);
                    await context.Out.WriteLineAsync($"Undone: the values the auto setup changed in project {projectKey} are back.").ConfigureAwait(false);
                    return ExitCodes.Ok;
                }

                await WriteAutoSetupAsync(context, projectKey, await ProjectAutoSetupRunner.RunAsync(registry, projectKey, ct).ConfigureAwait(false)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }
            catch (WorkspaceException ex)
            {
                throw new UsageException(ex.Message);
            }
        });
        return command;
    }

    private static async Task WriteAutoSetupAsync(CliContext context, string key, AutoSetupRecord record)
    {
        await context.Out.WriteLineAsync("Auto setup (what the repository already says):").ConfigureAwait(false);
        foreach (var d in record.Decisions)
        {
            var mark = d.Outcome switch
            {
                AutoSetupOutcomes.Applied => "set",
                AutoSetupOutcomes.NeedsPerson => "DECIDE",
                _ => "kept",
            };
            await context.Out.WriteLineAsync($"  [{mark}] {d.Item}: {d.Summary}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"         {d.Reason}").ConfigureAwait(false);
        }

        if (record.Decisions.Any(d => d.Outcome == AutoSetupOutcomes.Applied))
        {
            await context.Out.WriteLineAsync($"  Undo with 'autopilot project setup {key} --undo'.").ConfigureAwait(false);
        }

        await context.Out.WriteLineAsync().ConfigureAwait(false);
    }

    private static Command CreateRename(ProjectOptions options, CliContext context)
    {
        var oldKey = new Argument<string>("old") { Description = "The current project key." };
        var newKey = new Argument<string>("new") { Description = "The new project key." };
        var yes = new Option<bool>("--yes") { Description = "Do the rename. Without it the command only prints what would move." };
        var command = new Command("rename", "Rename a project key: moves its workspace folder and every row keyed by it, and keeps the old key as an alias. Refused while a pool run, a job or a triage of the project is active. A dry run without --yes.") { oldKey, newKey, yes };
        command.SetAction(async (parse, _) =>
        {
            var workspace = options.OpenWorkspace(parse);
            var rename = new ProjectRename(workspace, context.IsProcessAlive);
            var from = parse.GetRequiredValue(oldKey);
            var to = parse.GetRequiredValue(newKey);
            var apply = parse.GetValue(yes);
            ProjectRenamePlan plan;
            try
            {
                plan = apply ? rename.Apply(from, to) : rename.Plan(from, to);
            }
            catch (ProjectRenameException ex)
            {
                throw new UsageException(ex.Message);
            }

            await context.Out.WriteLineAsync(apply ? $"Renamed project {plan.OldKey} to {plan.NewKey}." : $"Dry run: project {plan.OldKey} would be renamed to {plan.NewKey}. Nothing was changed.").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"  Folder:  {plan.OldFolder} -> {plan.NewFolder}{(plan.FolderExists ? string.Empty : " (no folder yet, nothing to move)")}").ConfigureAwait(false);
            foreach (var (table, rows) in plan.Rows.Where(r => r.Rows > 0))
            {
                await context.Out.WriteLineAsync($"  {table,-28} {rows} row(s)").ConfigureAwait(false);
            }

            await context.Out.WriteLineAsync(apply
                ? $"  Alias:   {plan.OldKey} -> {plan.NewKey} (old links and --project {plan.OldKey} still work)"
                : "Add --yes to do it. Pause the pool first, and start it again with --project " + plan.NewKey + ".").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command CreateAdd(ProjectOptions options, CliContext context)
    {
        var key = new Argument<string>("key") { Description = "Short name: lower-case letters, digits, '-' and '_'." };
        var repo = new Option<string?>("--repo") { Description = "The repository's top-level folder. Default: the current folder." };
        var name = new Option<string?>("--name") { Description = "Display name. Default: the key." };
        var baseBranch = new Option<string?>("--base-branch") { Description = "Branch agent work starts from. Default: main, else master, else the current branch." };
        var source = new Option<string>("--source") { Description = "Where tasks come from: 'local' (files in the workspace) or 'azure-devops'.", DefaultValueFactory = _ => ProjectRegistry.LocalSource };
        source.AcceptOnlyFromAmong(ProjectRegistry.LocalSource, ProjectRegistry.AzureDevOpsSource);
        var detect = new Option<bool>("--detect") { Description = "Analyze the folder and use what it finds: base branch, build and test commands, paths, context documents and, for an Azure DevOps remote, the task source. Prints what was chosen and why. --name, --base-branch and --source still win." };
        var yes = new Option<bool>("--yes") { Description = "Do not ask anything: with --detect, save without 'Add this project?'; repository agent files stay off (repoAssets none)." };
        var set = new Option<string[]>("--set") { Description = "Change a value before saving: key=value. Keys: branchTemplate, commitTemplate, prTitleTemplate, baseBranch, commands.build, commands.test. Repeatable.", AllowMultipleArgumentsPerToken = false };
        var withoutBuildOption = new Option<bool>("--without-build") { Description = "For a repository without a buildable solution yet: save placeholder build and test commands, file the local task 'Set up build and test' and hold the pool's other tasks until it is closed (the same as the web wizard's setup-task step). Running it again does not file a second task." };
        var command = new Command("add", "Register a project and create its folder in the workspace. Nothing is written to the repository.") { key, repo, name, baseBranch, source, detect, yes, set, withoutBuildOption };
        command.SetAction(async (parse, ct) =>
        {
            var registry = new ProjectRegistry(options.OpenWorkspace(parse));
            var repoFolder = Path.GetFullPath(parse.GetValue(repo) ?? Directory.GetCurrentDirectory());
            var sets = parse.GetValue(set) ?? [];
            ProjectAnalysis? detected = null;
            ConventionProposal? conventions = null;
            if (parse.GetValue(detect))
            {
                ProjectDetection found;
                try
                {
                    found = await (context.Detector ?? ProjectProposal.DetectAsync)(repoFolder, ct).ConfigureAwait(false);
                }
                catch (ArgumentException ex)
                {
                    throw new UsageException(ex.Message);
                }

                detected = found.Analysis;
                conventions = found.Conventions;
            }

            repoFolder = detected?.Folder ?? repoFolder;
            var sourceGiven = parse.GetResult(source) is { Implicit: false };
            var taskSource = sourceGiven || detected is null ? parse.GetValue(source)! : detected.TaskSource.Value;
            var branch = parse.GetValue(baseBranch)?.Trim();
            var projectKey = parse.GetRequiredValue(key);

            // The repository's own settings file wins over detection (issue 634): the workspace copy starts from it.
            AutopilotConfig? seed = null;
            if (detected is null && ConfigLoader.Exists(repoFolder))
            {
                try
                {
                    seed = ConfigLoader.Load(repoFolder);
                }
                catch (ConfigException ex)
                {
                    throw new UsageException(ex.Message);
                }

                if (!sourceGiven)
                {
                    taskSource = seed.Modules.WorkItems.Type.Equals(ProjectRegistry.AzureDevOpsSource, StringComparison.OrdinalIgnoreCase)
                        ? ProjectRegistry.AzureDevOpsSource
                        : ProjectRegistry.LocalSource;
                }
            }

            var first = registry.Validate(new NewProject(projectKey, repoFolder, BaseBranch: branch ?? seed?.BaseBranch ?? detected?.BaseBranch.Value ?? "main", TaskSource: taskSource));
            if (first.Count > 0)
            {
                throw new UsageException(string.Join(Environment.NewLine, first));
            }

            AutopilotConfig config;
            if (detected is not null)
            {
                config = AnalysisApplier.ToConfig(detected);
                config = branch is null ? config : config with { BaseBranch = branch };
                config = ProjectProposal.WithConventions(config, conventions);
            }
            else if (seed is not null)
            {
                config = branch is null ? seed : seed with { BaseBranch = branch };
                // ADR 0293: a repository cannot name the script that starts the pool.
                config = config.Pool?.StartCommand is null ? config : config with { Pool = config.Pool with { StartCommand = null } };
            }
            else
            {
                config = await InitCommand.BuildDefaultsAsync(repoFolder, ct, branch).ConfigureAwait(false);
            }

            if (taskSource == ProjectRegistry.LocalSource && config.Modules.WorkItems.Type != "local")
            {
                // --source local after a detected Azure DevOps remote: keep the person's choice.
                config = config with { Modules = config.Modules with { WorkItems = new ModuleConfig { Type = "local" }, Publisher = new ModuleConfig { Type = "local" } } };
            }

            if (taskSource == ProjectRegistry.AzureDevOpsSource && config.Modules.WorkItems.Type != ProjectRegistry.AzureDevOpsSource)
            {
                config = config with
                {
                    Modules = config.Modules with
                    {
                        WorkItems = new ModuleConfig { Type = "azure-devops" },
                        Publisher = new ModuleConfig { Type = "azure-devops" },
                    },
                };
            }

            try
            {
                config = ProjectProposal.ApplySets(config, sets);
            }
            catch (ProposalException ex)
            {
                throw new UsageException(ex.Message);
            }

            var withoutBuild = parse.GetValue(withoutBuildOption);
            if (withoutBuild)
            {
                // The same placeholders the wizard saves (SetupWarning): a command given with --set stays.
                bool given(string k) => sets.Any(s => s.StartsWith(k + "=", StringComparison.Ordinal));
                config = config with
                {
                    Commands = config.Commands with
                    {
                        Build = given("commands.build") ? config.Commands.Build : SetupWarning.NotSetUpCommand,
                        Test = given("commands.test") ? config.Commands.Test : SetupWarning.NotSetUpCommand,
                    },
                    WritablePaths = config.WritablePaths.Count == 0 || config.WritablePaths.All(string.IsNullOrWhiteSpace) ? [.. new AutopilotConfig().WritablePaths] : config.WritablePaths,
                };
            }

            if (detected is not null)
            {
                await context.Out.WriteLineAsync(ProjectProposal.Describe(config, conventions)).ConfigureAwait(false);
                await context.Out.WriteLineAsync().ConfigureAwait(false);
                if (!parse.GetValue(yes))
                {
                    await context.Out.WriteAsync("Add this project? [y/N] ").ConfigureAwait(false);
                    var answer = (await context.In.ReadLineAsync(ct).ConfigureAwait(false))?.Trim();
                    if (!string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) && !string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase))
                    {
                        await context.Out.WriteLineAsync().ConfigureAwait(false);
                        await context.Out.WriteLineAsync("Nothing was added: no project, folder or settings were written.").ConfigureAwait(false);
                        return ExitCodes.Ok;
                    }
                }
            }

            var mayAsk = !parse.GetValue(yes) && (context.IsInputInteractive?.Invoke() ?? !(ReferenceEquals(context.In, Console.In) && Console.IsInputRedirected));
            // A person who is asked about the rule files decides; otherwise the auto setup below does (ADR 0105).
            var assetsAsked = seed is null && mayAsk && RepoAssetDetector.Detect(repoFolder).Any(a => a.Group == RepoAssetGroup.RulesAndInstructions);
            if (seed is null)
            {
                var assetsChoice = await RepoAssetsPrompt.AskAsync(repoFolder, mayAsk, context, ct).ConfigureAwait(false);
                config = config with { RepoAssets = assetsChoice.Value, RepoAssetFiles = assetsChoice.Files };
            }

            var record = registry.Add(new NewProject(projectKey, repoFolder, parse.GetValue(name) ?? detected?.DisplayName.Value, config.BaseBranch, taskSource));
            var folder = registry.Workspace.ProjectFolder(record.Key);
            if (seed is not null && branch is null && sets.Length == 0 && !withoutBuild)
            {
                // The same copy 'project import-local' makes, comments included.
                RepositorySettingsCopy.Copy(ConfigLoader.ConfigPath(record.RepositoryFolder), ConfigLoader.ConfigPath(record.RepositoryFolder, folder));
            }
            else
            {
                ConfigLoader.Save(config, record.RepositoryFolder, folder);
            }

            if (withoutBuild)
            {
                record = await SetupWarning.EnsureAsync(registry, record, ct).ConfigureAwait(false);
            }

            await context.Out.WriteLineAsync($"Added project {record.Key} ({record.DisplayName}).").ConfigureAwait(false);
            if (withoutBuild && SetupWarning.TaskOf(record) is { } setupTask)
            {
                await context.Out.WriteLineAsync($"  Setup task:   #{setupTask} \"{SetupWarning.TaskTitle}\"; the pool starts no other task until it is closed.").ConfigureAwait(false);
            }

            if (seed is not null)
            {
                await context.Out.WriteLineAsync($"Settings were seeded from {ConfigLoader.ConfigPath(record.RepositoryFolder)}; nothing was detected and no auto setup ran. The workspace copy is the one in use: after editing the repository file, run 'autopilot project import-local <repo> --key {record.Key}' to refresh it.").ConfigureAwait(false);
                if (seed.Pool?.StartCommand is not null)
                {
                    await context.Out.WriteLineAsync(StartCommandNotCopied).ConfigureAwait(false);
                }
            }

            await context.Out.WriteLineAsync($"  Repository:   {record.RepositoryFolder}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"  Data folder:  {folder}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"  Settings:     {ConfigLoader.ConfigPath(record.RepositoryFolder, folder)}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"  Task source:  {record.TaskSource}").ConfigureAwait(false);
            if (detected is not null)
            {
                await context.Out.WriteLineAsync().ConfigureAwait(false);
                await context.Out.WriteLineAsync("What was detected, and why (values in brackets say how sure the analyzer is):").ConfigureAwait(false);
                await context.Out.WriteLineAsync(AnalysisApplier.Describe(detected)).ConfigureAwait(false);
                await context.Out.WriteLineAsync().ConfigureAwait(false);
            }

            if (seed is not null)
            {
                // The repository's reviewed settings are used as they are; the auto setup would change them.
                await context.Out.WriteLineAsync($"Auto setup was skipped. Next: 'autopilot doctor --project {record.Key}'.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            try
            {
                var auto = await ProjectAutoSetupRunner.RunAsync(registry, record.Key, ct, repoAssetsChosen: assetsAsked).ConfigureAwait(false);
                await WriteAutoSetupAsync(context, record.Key, auto).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await context.Out.WriteLineAsync($"Auto setup did not run: {ex.Message}. Run 'autopilot project setup {record.Key}' later.").ConfigureAwait(false);
            }

            await context.Out.WriteLineAsync($"Next: 'autopilot doctor --project {record.Key}'.").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return command;
    }

    private static async Task<ProjectAnalysis> Analyze(string folder, CancellationToken ct)
    {
        try
        {
            return await ProjectAnalyzer.AnalyzeAsync(folder, ct).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            throw new UsageException(ex.Message);
        }
    }

    private static Command CreateAnalyze(CliContext context)
    {
        var folder = new Argument<string>("folder") { Description = "A repository folder (or any folder inside one)." };
        var json = new Option<bool>("--json") { Description = "Print JSON: every value with its evidence and confidence." };
        var command = new Command("analyze", "Look at a folder and suggest every project setting, with the file or rule behind each value. Read-only: nothing is written and no model is used.") { folder, json };
        command.SetAction(async (parse, ct) =>
        {
            var analysis = await Analyze(Path.GetFullPath(parse.GetRequiredValue(folder)), ct).ConfigureAwait(false);
            await context.Out.WriteLineAsync(parse.GetValue(json) ? analysis.ToJson() : AnalysisApplier.Describe(analysis)).ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command CreateList(ProjectOptions options, CliContext context)
    {
        var json = new Option<bool>("--json") { Description = "Print JSON." };
        var command = new Command("list", "List the registered projects.") { json };
        command.SetAction(async (parse, _) =>
        {
            var workspace = options.OpenWorkspace(parse);
            var projects = new ProjectRegistry(workspace).List();
            if (parse.GetValue(json))
            {
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(projects.Select(Describe), Json)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            if (projects.Count == 0)
            {
                await context.Out.WriteLineAsync($"No projects in {workspace.Root}. Add one with 'autopilot project add <key> --repo <folder>'.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            foreach (var p in projects)
            {
                await context.Out.WriteLineAsync($"{p.Key,-20} {p.TaskSource,-13} {p.RepositoryFolder}").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command CreateShow(ProjectOptions options, CliContext context)
    {
        var key = new Argument<string>("key") { Description = "Project key." };
        var json = new Option<bool>("--json") { Description = "Print JSON." };
        var command = new Command("show", "Show one project.") { key, json };
        command.SetAction(async (parse, _) =>
        {
            var workspace = options.OpenWorkspace(parse);
            var k = parse.GetRequiredValue(key);
            var found = new ProjectRegistry(workspace).Resolve(k) ?? throw new UsageException($"There is no project \"{k}\" in {workspace.Root}.");
            var p = found.Project;
            if (found.ViaAlias is not null)
            {
                await context.Error.WriteLineAsync(ProjectOptions.AliasNote(found.ViaAlias, p.Key)).ConfigureAwait(false);
            }

            if (parse.GetValue(json))
            {
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(Describe(p) with { DataFolder = workspace.ProjectFolder(p.Key) }, Json)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            await context.Out.WriteLineAsync($"Key:          {p.Key}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Name:         {p.DisplayName}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Repository:   {p.RepositoryFolder}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Base branch:  {p.BaseBranch}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Task source:  {p.TaskSource}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Data folder:  {workspace.ProjectFolder(p.Key)}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Created:      {p.CreatedAt:u}").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command CreateRemove(ProjectOptions options, CliContext context)
    {
        var key = new Argument<string>("key") { Description = "Project key." };
        var deleteData = new Option<bool>("--delete-data") { Description = "Also delete the project's workspace folder (settings, tasks, run output). Needs --yes." };
        var yes = new Option<bool>("--yes") { Description = "Confirm deleting the workspace data." };
        var command = new Command("remove", "Unlink a project. The repository is never touched; workspace data stays unless --delete-data --yes is given.") { key, deleteData, yes };
        command.SetAction(async (parse, _) =>
        {
            var wipe = parse.GetValue(deleteData);
            if (wipe && !parse.GetValue(yes))
            {
                throw new UsageException("--delete-data removes the project's settings, tasks and run output for good. Add --yes to confirm.");
            }

            var workspace = options.OpenWorkspace(parse);
            var k = parse.GetRequiredValue(key);
            var undeleted = new List<string>();
            try
            {
                if (!new ProjectRegistry(workspace).Remove(k, wipe, undeleted))
                {
                    throw new UsageException($"There is no project \"{k}\" in {workspace.Root}.");
                }
            }
            catch (ProjectBusyException busy)
            {
                throw new UsageException(busy.Message);
            }

            await context.Out.WriteLineAsync(wipe
                ? $"Removed project {k} and deleted {workspace.ProjectFolder(k)}."
                : $"Removed project {k}. Its data stays in {workspace.ProjectFolder(k)}.").ConfigureAwait(false);
            foreach (var id in undeleted)
            {
                await context.Out.WriteLineAsync($"Could not delete the Claude session {id}; the next sweep tries again.").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command CreateImportLocal(ProjectOptions options, CliContext context)
    {
        var folder = new Argument<string>("folder") { Description = "A repository folder that has a .autopilot/ folder." };
        var key = new Option<string?>("--key") { Description = "Project key. Default: made from the folder name." };
        var name = new Option<string?>("--name") { Description = "Display name. Default: the folder name." };
        var command = new Command("import-local", "Register a project from an existing .autopilot/ folder: copies its settings and tasks into the workspace and leaves the source untouched. With --key of a project already registered for this folder, only the settings are copied again.") { folder, key, name };
        command.SetAction(async (parse, _) =>
        {
            var repo = Path.GetFullPath(parse.GetRequiredValue(folder));
            var source = ProjectPaths.AutopilotFolder(repo);
            if (!Directory.Exists(repo) || !ConfigLoader.Exists(repo))
            {
                throw new UsageException($"{source} has no {AutopilotConfig.FileName}. Point to a repository that has a .autopilot/ folder.");
            }

            AutopilotConfig config;
            try
            {
                config = ConfigLoader.Load(repo);
            }
            catch (ConfigException ex)
            {
                throw new UsageException(ex.Message);
            }

            var registry = new ProjectRegistry(options.OpenWorkspace(parse));
            var projectKey = parse.GetValue(key) ?? KeyFromName(Path.GetFileName(repo.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
            var taskSource = config.Modules.WorkItems.Type.Equals(ProjectRegistry.AzureDevOpsSource, StringComparison.OrdinalIgnoreCase)
                ? ProjectRegistry.AzureDevOpsSource
                : ProjectRegistry.LocalSource;
            if (registry.Get(projectKey) is { } existing
                && string.Equals(Path.GetFullPath(existing.RepositoryFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), repo.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                // Refresh: the project is already registered for this repository, so only its settings are copied again.
                var current = registry.Workspace.ProjectFolder(existing.Key);
                if (RepositorySettingsCopy.Copy(ConfigLoader.ConfigPath(repo), ConfigLoader.ConfigPath(repo, current)))
                {
                    await context.Out.WriteLineAsync(StartCommandNotCopied).ConfigureAwait(false);
                }

                await context.Out.WriteLineAsync($"Refreshed the settings of project {existing.Key} from {source}: copied to {current}. Tasks were not copied. The source was not changed.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            var project = new NewProject(projectKey, repo, parse.GetValue(name) ?? Path.GetFileName(repo), config.BaseBranch, taskSource);
            var problems = registry.Validate(project);
            if (problems.Count > 0)
            {
                throw new UsageException(string.Join(Environment.NewLine, problems));
            }

            var record = registry.Add(project);
            var target = registry.Workspace.ProjectFolder(record.Key);
            if (RepositorySettingsCopy.Copy(ConfigLoader.ConfigPath(repo), ConfigLoader.ConfigPath(repo, target)))
            {
                await context.Out.WriteLineAsync(StartCommandNotCopied).ConfigureAwait(false);
            }

            var copied = CopyFolder(ProjectPaths.TasksFolder(repo), ProjectPaths.TasksFolder(repo, target));
            await context.Out.WriteLineAsync($"Imported {source} as project {record.Key}: settings and {copied} task file(s) copied to {target}. The source was not changed.").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return command;
    }

    private const string StartCommandNotCopied =
        "pool.startCommand was not taken from the repository: it names a program that runs outside the sandbox. Set it in the workspace settings yourself.";

    private static int CopyFolder(string from, string to)
    {
        if (!Directory.Exists(from))
        {
            return 0;
        }

        var count = 0;
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
            count++;
        }

        return count;
    }

    private static string KeyFromName(string name)
    {
        var chars = name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray();
        var key = new string(chars).Trim('-');
        return key.Length > ProjectRegistry.MaxKeyLength ? key[..ProjectRegistry.MaxKeyLength] : key;
    }

    private static ProjectView Describe(ProjectRecord p) =>
        new(p.Key, p.DisplayName, p.RepositoryFolder, p.BaseBranch, p.TaskSource, p.CreatedAt, null);

    private sealed record ProjectView(string Key, string DisplayName, string RepositoryFolder, string BaseBranch, string TaskSource, DateTimeOffset CreatedAt, string? DataFolder);
}
