using Autopilot.Core.Jobs;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>Everything the web UI needs from outside. Tests replace the parts that start processes or call the network.</summary>
public sealed class WebUiOptions
{
    public required Workspace Workspace { get; init; }

    public required ISetupChecker Checker { get; init; }

    public required IWorkItemSourceFactory Sources { get; init; }

    public required ProgramInfo Program { get; init; }

    /// <summary>Port to listen on. 0 picks a free one.</summary>
    public int Port { get; init; } = 5178;

    public IAzureDevOpsProbe? AzureDevOps { get; init; }

    /// <summary>
    /// The project's publisher for the knowledge base pull request (repository folder, config). Null, or a null result,
    /// means the project has none, so knowledge and decision changes stay uncommitted files in the project folder.
    /// </summary>
    public Func<string, Autopilot.Core.Config.AutopilotConfig, CancellationToken, Task<Autopilot.Core.Knowledge.IKbPullRequests?>>? KbPullRequests { get; init; }

    /// <summary>Mirrors line comments to the pull request of the project's tracker. Null means comments stay local.</summary>
    public ILineThreadMirror? LineMirror { get; set; }

    /// <summary>Reads the status of a run's draft pull request on the tracker (#495). Null means a merge there is not noticed.</summary>
    public IDraftPullRequestReader? DraftPullRequests { get; set; }

    /// <summary>The Claude Code sign-in of this computer. Null means the UI cannot read or renew it.</summary>
    public IClaudeAccount? ClaudeAccount { get; init; }

    /// <summary>Test seams of the Update button (fake release feed, runner, tool folder). Null means the real ones.</summary>
    public Autopilot.Core.Updates.UpdateOptions? Updates { get; init; }

    /// <summary>Reads the open GitHub issues for the intake (task 625). Null means gh, then the public REST API; a test gives a fake.</summary>
    public Autopilot.Core.Intake.IGitHubIssueReader? IssueReader { get; init; }

    /// <summary>Reads the remote branches a repository already knows, for releases found by <c>releases.branchPattern</c>. Null means the real reader; tests give a fixed list.</summary>
    public Autopilot.Core.Git.IRemoteBranchReader? RemoteBranches { get; init; }

    /// <summary>
    /// Builds the service that publishes the waiting local drafts with the project's publisher (task 1134): repository folder, settings,
    /// data folder, local tasks and the process runner of the git and gh calls. Null: the GitHub publisher only (the Azure DevOps
    /// publisher is built by the command line host).
    /// </summary>
    public Func<string, Autopilot.Core.Config.AutopilotConfig, string, Autopilot.Core.Tasks.LocalTaskService?, Autopilot.Core.Intake.GhProcessRun?, Autopilot.Core.PullRequests.DraftPublishService>? DraftPublishers { get; init; }

    public IJobLauncher Launcher { get; init; } = new DetachedProcessLauncher();

    public IProcessKiller Killer { get; init; } = new ProcessTreeKiller();

    public IScheduler? Scheduler { get; init; }

    /// <summary>The Claude app's scheduled-tasks folder the import reads. Null means <c>~/.claude/scheduled-tasks</c>.</summary>
    public string? ClaudeTasksFolder { get; init; }

    /// <summary>The clock and local time zone of the Automations page (next runs, the zone shown). Tests set a fake one.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>
    /// The read-only run that answers a question on the Knowledge page (task 728), made for one project. Null means the build has
    /// none: the endpoint then says so with 503. A test gives one over a fake runner.
    /// </summary>
    public Func<Autopilot.Core.Workspace.ProjectRecord, Autopilot.Core.Knowledge.KbAsk?>? KbAsk { get; init; }

    public Func<int, bool>? IsProcessAlive { get; init; }

    /// <summary>Looks up an environment variable (the wizard only reports whether a named variable is set).</summary>
    public Func<string, string?> Environment { get; init; } = System.Environment.GetEnvironmentVariable;

    /// <summary>Address to listen on. Loopback unless the person asks otherwise; anything else makes the key mandatory.</summary>
    public System.Net.IPAddress BindAddress { get; init; } = System.Net.IPAddress.Loopback;

    /// <summary>True or false forces the key on or off; null reads the workspace setting <c>ui.requireKey</c>. Not loopback means always on.</summary>
    public bool? RequireKey { get; init; }

    /// <summary>Fixed key, for tests. Null means the persistent key of the workspace.</summary>
    public string? SessionKey { get; init; }

    /// <summary>How long a tracker list is reused. Zero turns the cache off.</summary>
    public TimeSpan TrackerCacheTtl { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets one line per request (method, path, status, milliseconds). Null logs nothing.</summary>
    public Action<string>? RequestLog { get; init; }

    /// <summary>Test seam: the head commit of a base branch (folder, branch). Null reads it with git.</summary>
    public Func<string, string, CancellationToken, Task<string?>>? BaseCommit { get; init; }

    internal WorkItemCache ListCache => _cache.Value;

    private readonly Lazy<WorkItemCache> _cache;

    public WebUiOptions()
    {
        _cache = new Lazy<WorkItemCache>(() => new WorkItemCache(TrackerCacheTtl), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string Version { get; init; } = "1.0.0";
}
