using System.CommandLine;
using System.Text.Json.Nodes;
using Autopilot.Core.Settings;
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
        };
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
