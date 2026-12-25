using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Jobs;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Settings;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Extensions.Logging;

namespace Autopilot.Web;

/// <summary>The core services of one registered project, built for one request.</summary>
public sealed class ProjectScope
{
    public ProjectScope(WebUiOptions options, ProjectRecord project)
    {
        Options = options;
        Project = project;
        Workspace = options.Workspace;
        DataFolder = Workspace.ProjectFolder(project.Key);
        Pool = new PoolService(Workspace, project.Key);
        Runs = new RunStore(Workspace, project.Key);
        AgentRuns = new AgentRunStore(Workspace, project.Key);
        PipelineRuns = new PipelineRunStore(Workspace, project.Key);
        Jobs = new JobService(Workspace, project.Key, options.IsProcessAlive);
        Lock = new ProjectRunLock(Workspace, options.IsProcessAlive);
        Settings = new ProjectSettingsService(project.RepositoryFolder, DataFolder, project.Key, () => new ProjectRegistry(options.Workspace).List().Select(p => p.Key).ToList());
        Triage = new TriageStore(project.RepositoryFolder, DataFolder);
        if (project.TaskSource == ProjectRegistry.LocalSource)
        {
            var service = new LocalTaskService(Workspace, project.Key);
            // Same rule as the command line: task files that were never imported keep being read until they are.
            var tasksFolder = Path.Combine(DataFolder, "tasks");
            LegacyTaskFiles = Directory.Exists(tasksFolder) && Directory.EnumerateFiles(tasksFolder, "*.md").Any()
                && service.List(includeClosed: true).Count == 0;
            LocalTasks = LegacyTaskFiles ? null : service;
        }
    }

    /// <summary>The log of the web host; set at start-up.</summary>
    public static ILogger Logger { get; set; } = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    public WebUiOptions Options { get; }

    public ProjectRecord Project { get; }

    public Workspace Workspace { get; }

    public string DataFolder { get; }

    public PoolService Pool { get; }

    public RunStore Runs { get; }

    /// <summary>The stored steps of task runs: the log by stage, the cost and the live sub-steps of the Pipeline panel.</summary>
    public AgentRunStore AgentRuns { get; }

    /// <summary>The run model of the tasks (ADR 0202): the pages read the step and status of a task run from here.</summary>
    public PipelineRunStore PipelineRuns { get; }

    public JobService Jobs { get; }

    public ProjectRunLock Lock { get; }

    public ProjectSettingsService Settings { get; }

    public TriageStore Triage { get; }

    /// <summary>The tasks kept in the workspace database; null for a tracker project or while task files wait for an import.</summary>
    public LocalTaskService? LocalTasks { get; }

    public bool LegacyTaskFiles { get; }

    /// <summary>A list that never waits for the tracker: the cached list or the kept copies (see <see cref="CachedWorkItemSource.ListOpenWithoutWaiting"/>). For the small counters.</summary>
    public WorkItemListService CreateCachedList() => CreateList(withoutWaiting: true);

    private sealed class NoWaitSource(CachedWorkItemSource inner) : IWorkItemSource
    {
        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => Task.FromResult(inner.ListOpenWithoutWaiting());

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => inner.GetAsync(id, ct);

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => inner.RecordTriageAsync(id, result, ct);
    }

    public WorkItemListService CreateList() => CreateList(withoutWaiting: false);

    /// <summary>
    /// A list from what the workspace holds: a tracker project gives its kept copies and no read of the tracker is started,
    /// so a page that stays open all day asks the tracker nothing.
    /// </summary>
    public WorkItemListService CreateStoredList()
    {
        if (Project.TaskSource == ProjectRegistry.LocalSource)
        {
            return CreateList();
        }

        var config = ConfigLoader.Load(Project.RepositoryFolder, DataFolder);
        return new WorkItemListService(new StoredSource(StoredCopies(new LocalTaskService(Workspace, Project.Key))), Triage, Pool, Runs,
            ReleaseCatalog.For(config.Releases, Project.RepositoryFolder, Options.RemoteBranches));
    }

    private sealed class StoredSource(IReadOnlyList<WorkItem> items) : IWorkItemSource
    {
        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => Task.FromResult(items);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult(items.FirstOrDefault(i => i.Id == id));

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => throw new NotSupportedException("The kept copies are only read.");
    }

    /// <summary>
    /// The list for a page read (a GET that changes nothing by the list). Right after a start it does not wait for the
    /// tracker: the kept copies are shown and the next refresh of the page shows the live list. Otherwise as <see cref="CreateList()"/>.
    /// </summary>
    public WorkItemListService CreatePageList() => CreateList(withoutWaiting: ServesKeptList);

    /// <summary>True right after a start for a tracker project that has kept copies to show.</summary>
    public bool ServesKeptList =>
        Project.TaskSource != ProjectRegistry.LocalSource
        && Options.ListCache.NeverRead(Project.Key)
        && StoredCopies(new LocalTaskService(Workspace, Project.Key)).Count > 0;

    private WorkItemListService CreateList(bool withoutWaiting)
    {
        var config = ConfigLoader.Load(Project.RepositoryFolder, DataFolder);
        var source = Options.Sources.Create(Project.RepositoryFolder, config, DataFolder, LocalTasks);
        if (Project.TaskSource != ProjectRegistry.LocalSource)
        {
            // The copies in the workspace follow every list read from the tracker (ADR 0080), so the task panel
            // shows the same items, text and state as the list next to it.
            var copies = new TrackerImportService(new LocalTaskService(Workspace, Project.Key));
            var cached = new CachedWorkItemSource(source, Options.ListCache, Project.Key) {
                Fetched = (items, groups) =>
                {
                    var report = copies.Follow(items, Options.Clock.GetUtcNow(), null, groups);
                    if (report.Warning is { } warning)
                    {
                        Logger.LogWarning("Project {Project}: {Warning}", Project.Key, warning);
                    }
                },
                StoredList = () => StoredCopies(new LocalTaskService(Workspace, Project.Key)),
            };
            source = withoutWaiting ? new NoWaitSource(cached) : cached;
        }

        return new WorkItemListService(source, Triage, Pool, Runs, ReleaseCatalog.For(config.Releases, Project.RepositoryFolder, Options.RemoteBranches));
    }

    /// <summary>The open copies of tracker items as work items (not the group rows): what the page shows while the tracker cannot be read.</summary>
    internal static IReadOnlyList<WorkItem> StoredCopies(LocalTaskService tasks) => StoredCopies(tasks, tasks.Iterations());

    internal static IReadOnlyList<WorkItem> StoredCopies(LocalTaskService tasks, IReadOnlyDictionary<string, string> iterations) =>
    [
        .. tasks.List()
            .Where(t => t.ExternalId is not null && !t.Labels.Contains(TrackerImportService.GroupLabel, StringComparer.OrdinalIgnoreCase))
            .Select(t => new WorkItem(t.ExternalId!, t.Title, t.Body, t.Labels, t.ExternalUrl, "open", null, iterations.GetValueOrDefault(t.ExternalId!))),
    ];

    public ScheduleServiceFactory Schedule => new(this);

    /// <summary>The command line a detached or scheduled run starts, quoted for a shell.</summary>
    public string ProgramCommandLine() => Autopilot.Core.Scheduling.JobDefaults.CommandLine(Options.Program.File, Options.Program.Arguments, Project.Key, Workspace.Root);

    public string CommandLine(IEnumerable<string> extra) =>
        string.Join(' ', new[] { Options.Program.File }.Concat(Options.Program.Arguments).Concat(extra).Select(Quote));

    private static string Quote(string part) => part.Length > 0 && part.All(c => !char.IsWhiteSpace(c) && c != '"') ? part : "\"" + part + "\"";

    public readonly record struct ScheduleServiceFactory(ProjectScope Scope)
    {
        public Autopilot.Core.Scheduling.ScheduleService Create() => new(
            Scope.Workspace, Scope.Project.Key,
            Scope.Options.Scheduler ?? (OperatingSystem.IsWindows()
                ? new Autopilot.Core.Scheduling.WindowsTaskScheduler()
                : new Autopilot.Core.Scheduling.CronScheduler()),
            null, Autopilot.Core.Scheduling.JobDefaults.WorkingDirectory(Scope.Workspace));
    }
}

/// <summary>Finds a project by key and builds its scope.</summary>
public sealed class ProjectScopes(WebUiOptions options)
{
    public ProjectScope Get(string key)
    {
        var project = new ProjectRegistry(options.Workspace).Resolve(key)?.Project
            ?? throw new NotFoundException($"There is no project \"{key}\".");
        return new ProjectScope(options, project);
    }
}

/// <summary>The thing asked for does not exist (HTTP 404).</summary>
public sealed class NotFoundException(string message, string? url = null) : Exception(message)
{
    /// <summary>Where the thing lives instead (a tracker work item's page); null when unknown.</summary>
    public string? Url { get; } = url;
}

/// <summary>The request cannot be done now, for example a run is already active (HTTP 409).</summary>
public sealed class ConflictException(string message) : Exception(message);
