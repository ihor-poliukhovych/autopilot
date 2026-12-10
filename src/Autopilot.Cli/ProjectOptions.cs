using System.CommandLine;
using Autopilot.Core.Workspace;

namespace Autopilot.Cli;

/// <summary>
/// Which project a command works on. <see cref="RepoRoot"/> is the git repository; <see cref="DataFolder"/> is the
/// workspace folder of the project's settings, tasks and out/, or null for the repository-local <c>.autopilot/</c>.
/// </summary>
public sealed record ProjectTarget(string RepoRoot, string? DataFolder, ProjectRecord? Project = null, Autopilot.Core.Workspace.Workspace? Workspace = null)
{
    /// <summary>The workspace tasks of a registered project that keeps its tasks locally; null otherwise.</summary>
    /// <remarks>
    /// A project that still has task files in its workspace folder and no tasks in the database keeps reading those
    /// files until <c>task import-files</c> moves them, so existing projects do not lose their tasks.
    /// </remarks>
    public Autopilot.Core.Tasks.LocalTaskService? LocalTasks
    {
        get
        {
            if (Project is not { TaskSource: ProjectRegistry.LocalSource } || Workspace is null)
            {
                return null;
            }

            var service = new Autopilot.Core.Tasks.LocalTaskService(Workspace, Project.Key);
            var legacy = DataFolder is not null && Directory.Exists(Path.Combine(DataFolder, "tasks"))
                && Directory.EnumerateFiles(Path.Combine(DataFolder, "tasks"), "*.md").Any();
            return legacy && service.List(includeClosed: true).Count == 0 ? null : service;
        }
    }

    /// <summary>Pool, jobs, runs and schedules are kept per registered project; a repository-local folder has none.</summary>
    public (ProjectRecord Project, Autopilot.Core.Workspace.Workspace Workspace) RequireRegistered() =>
        Project is not null && Workspace is not null
            ? (Project, Workspace)
            : throw new UsageException("This command needs a registered project. Run 'autopilot project add <key> --repo <folder>' (or 'project import-local'), then pass --project <key>.");
}

/// <summary>The global <c>--project</c> and <c>--workspace</c> options.</summary>
public sealed class ProjectOptions
{
    private readonly TextWriter _notices;

    /// <summary>The note that an old project key was used (<see cref="AliasNote"/>) goes to this writer; default: the error stream.</summary>
    public static string AliasNote(string alias, string key) =>
        $"Note: project \"{alias}\" was renamed to \"{key}\". Use --project {key}; the old key still works.";

    public ProjectOptions(TextWriter? notices = null)
    {
        _notices = notices ?? Console.Error;
        Project = new Option<string>("--project")
        {
            Description = "A registered project key (data lives in the workspace), or a repository folder that has its own .autopilot/. Default: the current folder.",
            Recursive = true,
        };
        Workspace = new Option<string>("--workspace")
        {
            Description = $"Workspace folder. Default: the {Autopilot.Core.Workspace.Workspace.EnvironmentVariable} environment variable, else .autopilot in your user profile.",
            Recursive = true,
        };
    }

    public Option<string> Project { get; }

    public Option<string> Workspace { get; }

    public void AddTo(Command command)
    {
        command.Options.Add(Project);
        command.Options.Add(Workspace);
    }

    public Autopilot.Core.Workspace.Workspace OpenWorkspace(ParseResult parse)
    {
        var workspace = Autopilot.Core.Workspace.Workspace.Resolve(parse.GetValue(Workspace), notice: Console.Error.WriteLine);
        new WorkspaceHistory(workspace.Root).EnsureAtStart(); // first start on an existing workspace: git init and the initial import
        return workspace;
    }

    /// <summary>
    /// A value that is a registered key selects the workspace project. Otherwise it is a repository folder, as
    /// before. With no value the current folder is used the old way.
    /// </summary>
    public ProjectTarget Resolve(ParseResult parse)
    {
        var value = parse.GetValue(Project);
        if (!string.IsNullOrWhiteSpace(value) && ProjectRegistry.IsValidKey(value.Trim().ToLowerInvariant()))
        {
            var workspace = OpenWorkspace(parse);
            var resolved = new ProjectRegistry(workspace).Resolve(value);
            if (resolved is { } found)
            {
                var record = found.Project;
                if (found.ViaAlias is not null)
                {
                    _notices.WriteLine(AliasNote(found.ViaAlias, record.Key));
                }

                if (!Directory.Exists(record.RepositoryFolder))
                {
                    throw new UsageException($"The repository folder of project \"{record.Key}\" no longer exists: {record.RepositoryFolder}");
                }

                return new ProjectTarget(record.RepositoryFolder, workspace.ProjectFolder(record.Key), record, workspace);
            }

            if (!Directory.Exists(value))
            {
                var keys = new ProjectRegistry(workspace).List().Select(p => p.Key).ToList();
                var known = keys.Count == 0 ? "No projects are registered." : $"Registered projects: {string.Join(", ", keys)}.";
                throw new UsageException($"There is no project \"{value}\" in the workspace {workspace.Root}. {known} Run 'autopilot project list', or pass a repository folder.");
            }
        }

        return new ProjectTarget(CliApp.ResolveProject(value), null);
    }
}
