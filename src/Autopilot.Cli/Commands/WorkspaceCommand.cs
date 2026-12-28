using System.CommandLine;
using System.Text.Json.Nodes;
using Autopilot.Core.Research;
using Autopilot.Core.Settings;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Cli.Commands;

/// <summary><c>autopilot workspace history</c> and <c>restore</c>: the git history of the project settings (ADR 0098).</summary>
public static class WorkspaceCommand
{
    public static Command Create(ProjectOptions projectOption, CliContext context)
    {
        return new Command("workspace", "The workspace folder keeps a local git history of the project settings.")
        {
            CreateHistory(projectOption, context),
            CreateRestore(projectOption, context),
            CreateResearchFolder(projectOption, context),
        };
    }

    // ADR 0117: the private folders a research run may read. Only this command writes the list.
    private static Command CreateResearchFolder(ProjectOptions projectOption, CliContext context)
    {
        static ResearchFolderApprovalStore Open(ProjectOptions projectOption, ParseResult parse)
        {
            var (project, workspace) = projectOption.Resolve(parse).RequireRegistered();
            return new ResearchFolderApprovalStore(workspace, project.Key);
        }

        var list = new Command("list", "List the private folders a person approved for the research runs of the project.");
        list.SetAction(async (parse, _) =>
        {
            var approvals = Open(projectOption, parse).Approvals();
            foreach (var a in approvals)
            {
                await context.Out.WriteLineAsync($"{a.Folder}  (approved by {a.ApprovedBy}, {a.ApprovedAt:yyyy-MM-dd})").ConfigureAwait(false);
            }

            if (approvals.Count == 0)
            {
                await context.Out.WriteLineAsync("No folder is approved: research runs read nothing outside the repository, and a task that names one fails.").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });

        var addFolder = new Argument<string>("folder") { Description = "The folder to approve, a full path. Research runs may then read everything in it (never write)." };
        var add = new Command("add", "Approve a private folder for the research runs of the project. A person types 'yes' at a terminal; a shell without a terminal is refused.") { addFolder };
        add.SetAction(async (parse, _) =>
        {
            // Not a flag and not an argument: an agent cannot answer for the person. No terminal, no approval.
            var interactive = context.IsInputInteractive?.Invoke() ?? !(ReferenceEquals(context.In, Console.In) && Console.IsInputRedirected);
            if (!interactive)
            {
                throw new UsageException("Approving a folder needs a person at a terminal: this command asks for a typed 'yes' and cannot run from a script or an agent.");
            }

            var store = Open(projectOption, parse);
            string full;
            try
            {
                full = ResearchFolderPaths.Validate(parse.GetRequiredValue(addFolder), projectOption.OpenWorkspace(parse).Root);
            }
            catch (ArgumentException ex)
            {
                throw new UsageException(ex.Message);
            }

            await context.Out.WriteLineAsync($"Research runs of this project will be able to read everything in {full} (read only). Type yes to approve:").ConfigureAwait(false);
            var answer = (await context.In.ReadLineAsync().ConfigureAwait(false))?.Trim();
            if (!string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase))
            {
                await context.Out.WriteLineAsync("Not approved: nothing was written.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            store.Add(full, LocalTaskService.DefaultAuthor(), TimeProvider.System.GetUtcNow());
            await context.Out.WriteLineAsync($"Approved {full} for the research runs of the project.").ConfigureAwait(false);
            return ExitCodes.Ok;
        });

        var removeFolder = new Argument<string>("folder") { Description = "The approved folder to withdraw." };
        var remove = new Command("remove", "Withdraw the approval of a folder.") { removeFolder };
        remove.SetAction(async (parse, _) =>
        {
            string wanted;
            try
            {
                wanted = ResearchFolderPaths.Normalize(parse.GetRequiredValue(removeFolder));
            }
            catch (ArgumentException ex)
            {
                throw new UsageException(ex.Message);
            }

            if (!Open(projectOption, parse).Remove(wanted))
            {
                throw new UsageException($"{wanted} is not approved. Run 'autopilot workspace research-folder list'.");
            }

            await context.Out.WriteLineAsync($"Withdrew the approval of {wanted}.").ConfigureAwait(false);
            return ExitCodes.Ok;
        });

        return new Command("research-folder", "The private folders outside the repository that research runs may read, approved by a person (ADR 0117).") { list, add, remove };
    }

    private static Command CreateHistory(ProjectOptions projectOption, CliContext context)
    {
        var limit = new Option<int>("--limit") { Description = "Most commits to list.", DefaultValueFactory = _ => 20 };
        var command = new Command("history", "List the commits of the settings history: short hash, time, message. With --project, only that project's settings (its history continues across a rename).") { limit };
        command.SetAction(async (parse, _) =>
        {
            string root;
            string? key = null;
            if (!string.IsNullOrWhiteSpace(parse.GetValue(projectOption.Project)))
            {
                var (project, workspace) = projectOption.Resolve(parse).RequireRegistered();
                root = workspace.Root;
                key = project.Key;
            }
            else
            {
                root = projectOption.OpenWorkspace(parse).Root;
            }

            var history = new WorkspaceHistory(root);
            history.EnsureAtStart();
            var commits = history.List(key, Math.Max(1, parse.GetValue(limit)));
            if (commits.Count == 0)
            {
                await context.Out.WriteLineAsync("No settings history yet.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            foreach (var commit in commits)
            {
                await context.Out.WriteLineAsync(WorkspaceHistory.Format(commit)).ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command CreateRestore(ProjectOptions projectOption, CliContext context)
    {
        var commit = new Argument<string>("commit") { Description = "The commit (short or full hash) from 'workspace history'." };
        var yes = new Option<bool>("--yes") { Description = "Write the old version back. Without it the command only shows the diff." };
        var command = new Command("restore", "Show how a project's autopilot.json of an older commit differs from the current file; with --yes write the old version back as a new commit (settings(<key>): restore <hash>). Needs --project <key>. History is never rewritten.") { commit, yes };
        command.SetAction(async (parse, _) =>
        {
            if (string.IsNullOrWhiteSpace(parse.GetValue(projectOption.Project)))
            {
                throw new UsageException("restore needs --project <key>.");
            }

            var target = projectOption.Resolve(parse);
            var (project, workspace) = target.RequireRegistered();
            var history = new WorkspaceHistory(workspace.Root);
            var reference = parse.GetRequiredValue(commit);
            var found = history.Find(reference) ?? throw new UsageException($"There is no commit \"{reference}\" in the settings history. Run 'autopilot workspace history --project {project.Key}'.");
            var old = history.ReadSettingsAt(found.Hash, project.Key)
                ?? throw new UsageException($"Commit {found.ShortHash} has no settings of project \"{project.Key}\".");
            var settings = new ProjectSettingsService(target.RepoRoot, target.DataFolder);
            var current = File.Exists(settings.Path) ? File.ReadAllText(settings.Path) : string.Empty;
            var diff = history.DiffText(current, old);
            if (diff.Length == 0)
            {
                await context.Out.WriteLineAsync($"The current settings of {project.Key} are the same as in {found.ShortHash}. Nothing to restore.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            await context.Out.WriteLineAsync($"Changes to go from the current autopilot.json of {project.Key} back to {found.ShortHash}:").ConfigureAwait(false);
            await context.Out.WriteLineAsync(diff).ConfigureAwait(false);
            if (!parse.GetValue(yes))
            {
                await context.Out.WriteLineAsync("Nothing was changed. Add --yes to write this version back as a new commit.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            JsonObject whole;
            try
            {
                whole = JsonNode.Parse(old, null, new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                    ?? throw new UsageException("The old file is not a JSON object.");
            }
            catch (System.Text.Json.JsonException ex)
            {
                throw new UsageException("The old file is not valid JSON: " + ex.Message);
            }

            try
            {
                settings.Replace(whole, $"settings({project.Key}): restore {found.ShortHash}");
            }
            catch (SettingsInvalidException ex)
            {
                throw new UsageException(ex.Message);
            }

            await context.Out.WriteLineAsync($"Restored {project.Key} to {found.ShortHash} as a new commit.").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return command;
    }
}
