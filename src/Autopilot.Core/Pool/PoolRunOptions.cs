using System.Globalization;
using System.Text;
using AnswerVerdict = Autopilot.Core.Pool.MasterAnswering.AnswerVerdict;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using Autopilot.Core.Triage;

namespace Autopilot.Core.Pool;

/// <summary>Everything the unattended pool needs besides the queue. All parts are optional: without them the pool is the plain, attended one.</summary>
public sealed class PoolRunOptions
{
    /// <summary>The pool settings, read again before each task starts so a changed concurrency applies to the next one.</summary>
    public Func<PoolConfig> Config { get; init; } = () => new PoolConfig();

    /// <summary>Forces unattended mode on (the <c>--unattended</c> flag). Null follows <c>pool.unattended</c>.</summary>
    public bool? Unattended { get; init; }

    public IPoolMaster? Master { get; init; }

    /// <summary>The project's risk paths, read when a question is looked at. A task that touches one never gets the default option applied. Null: none.</summary>
    public Func<IReadOnlyList<string>>? RiskPaths { get; init; }

    /// <summary>triage.autoRetriageMax: how many times in 24 hours the pool triages a task again because its text changed. Null: the default.</summary>
    public Func<int>? StaleRetriageMax { get; init; }

    /// <summary>
    /// The run folder of a task (its checkpoint, review rounds and gate result), for the task signals of the self-check
    /// (ADR 0054). Null: the self-check looks only at the pool as a whole.
    /// </summary>
    public Func<string, string?>? RunFolder { get; init; }

    public IPoolTasks? Tasks { get; init; }

    /// <summary>
    /// The release this run covers, fixed when the options are built: a release name, or "none" for the tasks
    /// without a release. Only queued tasks of that release start; the others stay in the pool. Null or empty: no scope,
    /// every queued task is taken (a project without releases).
    /// </summary>
    public string? Release { get; init; }

    /// <summary>What started this run when it was not a person or the schedule, e.g. "auto-start after a task was queued" (ADR 0204). Recorded as an <see cref="PoolRunEvent.AutoStart"/> event.</summary>
    public string? StartedBy { get; init; }

    /// <summary>The name of the release a task belongs to (<see cref="Config.ReleaseCatalog.ReleaseOf"/>), or null when it has none. Used with <see cref="Release"/>.</summary>
    public Func<string, CancellationToken, Task<string?>>? ReleaseOf { get; init; }

    /// <summary>
    /// The id of the project's "Set up build and test" task while its setup warning is on, read again before each
    /// task starts. While it is set, every other task is refused. Null when there is no warning.
    /// </summary>
    public Func<string?>? SetupTask { get; init; }

    /// <summary>Does the tasks labelled <c>research</c>: no triage, worktree, gate or merge; the run ends with a report for a person.</summary>
    public Research.IPoolResearch? Research { get; init; }

    /// <summary>
    /// Where a run records the process groups it started (macOS, Linux), so the next start can end those of a dead run
    /// (ADR 0190). Setting this or <see cref="ContainmentBackend"/> puts every agent and gate process of the run in a containment.
    /// </summary>
    public string? ContainmentFolder { get; init; }

    /// <summary>The platform part of the containment. Null uses the Job Object (Windows) or the process group (elsewhere). A test gives a fake.</summary>
    public Process.IContainmentBackend? ContainmentBackend { get; init; }

    public PoolStateStore? State { get; init; }

    public TaskRunLock? TaskLock { get; init; }

    /// <summary>Where the pool writes the run of each attempt at a task (ADR 0202). Null writes none. Nothing reads it yet.</summary>
    public Autopilot.Core.Runs.PipelineRunStore? TaskRuns { get; init; }

    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>
    /// Waits before a free try again:a helper run that gave no answer, a held file or git lock. Null waits on
    /// <see cref="Clock"/>. A test gives its own, so it never waits on a sleep.
    /// </summary>
    public Func<TimeSpan, CancellationToken, Task>? Wait { get; init; }

    /// <summary>A number from 0 to 1 that spreads the free pauses (jitter, up to a fifth more). Null uses a random one.</summary>
    public Func<double>? Jitter { get; init; }

    /// <summary>The subscription usage in percent when it is known, otherwise null (then only <c>maxAgentRuns</c> limits).</summary>
    public Func<double?>? UsagePercent { get; init; }

    /// <summary>No task is started after this local time of day (a night run that stops at six).</summary>
    public TimeOnly? Until { get; init; }

    /// <summary>The absolute stop time of the run this one replaces (a watchdog restart). Used instead of the next <see cref="Until"/> time of day.</summary>
    public DateTimeOffset? UntilAt { get; init; }

    /// <summary>Called once the run holds the project lock, with its absolute stop time (null without <see cref="Until"/>).</summary>
    public Action<DateTimeOffset?>? OnStarted { get; init; }

    /// <summary>
    /// Asks for a pool start at the reset time of a usage limit, with what is left of the task limit. Called when an
    /// unattended run ends in that pause. Returns null, or why no start could be scheduled. Null schedules nothing.
    /// </summary>
    public Func<DateTimeOffset, int?, CancellationToken, Task<string?>>? ScheduleRestart { get; init; }

    /// <summary>
    /// The workspace sign-ins (ADR 0074). A usage limit or a lost login takes one sign-in out of the rotation, and the pool
    /// pauses only when every sign-in is out, until the earliest reset. Null or no sign-in added: one login, as before.
    /// </summary>
    public Autopilot.Core.Workspace.ClaudeSignInRotation? SignIns { get; init; }

    /// <summary>
    /// Reads the usage of the sign-ins now and then, from the pool loop (ADR 0331). The rotation then chooses by the stored
    /// readings. Null: no reading, and the sign-ins take turns.
    /// </summary>
    public Autopilot.Core.Workspace.ClaudeSignInUsageReader? SignInUsage { get; init; }

    /// <summary>Reads the load of the machine before one more agent starts (<c>pool.resources</c>). Null: no check.</summary>
    public IMachineLoad? MachineLoad { get; init; }

    /// <summary>Names the processes that use the most memory in the pool log line for a memory wait. Null: the line says none could be read.</summary>
    public IProcessProbe? ProcessProbe { get; init; }

    /// <summary>How often a pool with waiting tasks looks at the settings again while agents work.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Called each time the background triage step has looked at the waiting tasks and starts nothing: with those
    /// tasks and the number of its triages still running. A test waits for this instead of for a length of time.
    /// </summary>
    public Action<IReadOnlyList<string>, int>? TriageAheadIdle { get; init; }

    /// <summary>How often a running pool records that it is alive.</summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>A run that has not beaten for this long is dead: its slots and locks are released.</summary>
    public TimeSpan StaleAfter { get; init; } = PoolStateStore.DefaultStaleAfter;

    /// <summary>
    /// Tells whether a child process of this run (a gate build or test, an agent) is still alive. While one is, the heartbeat timer
    /// beats even when the run's loop is silent. Null reads the processes started through <see cref="Process.ProcessRunner"/>.
    /// </summary>
    public Func<bool>? ChildProcessAlive { get; init; }

    /// <summary>Tells whether a process still runs. Null uses the operating system.</summary>
    public Func<int, bool>? IsProcessAlive { get; init; }

    /// <summary>The id of this process (a test gives its own). Null uses the real one.</summary>
    public Func<int>? CurrentPid { get; init; }

    /// <summary>Where the run's events are appended (one run id per <c>RunAsync</c> call). Null records nothing.</summary>
    public PoolRunEventStore? Events { get; init; }

    /// <summary>Where the record of the finished run is written. Null keeps no history.</summary>
    public PoolRunHistoryStore? History { get; init; }

    /// <summary>The integration branch of the run, read when it finishes. Null or a null result means none.</summary>
    public Func<string?>? IntegrationBranch { get; init; }

    /// <summary>The link of the final pull request, read when the run finishes. Null or a null result means none.</summary>
    public Func<string?>? FinalPrUrl { get; init; }

    /// <summary>
    /// Tells whether the pool runs inside an app container (see <see cref="Process.AppContainer"/>). When it says
    /// yes, the run's first event is a warning. Null does not check.
    /// </summary>
    public Func<bool>? AppContainerDetector { get; init; }

    /// <summary>
    /// Stores the steps of each task's run. The runner points it at the pool run and the task's attempt and
    /// stores the merge into the integration branch; the pipeline and the master store their own steps. Null stores nothing.
    /// </summary>
    public AgentRunRecorder? AgentRuns { get; init; }

    /// <summary>The implementer's resolved model and effort for a task (flag, labels, settings), stored in its run record. Null stores none.</summary>
    public Func<string, Models.ResolvedRole?>? ResolveModels { get; init; }

    /// <summary>
    /// Closes the tasks whose work reached the base branch since the last look. Called when a run starts and
    /// after each merge, so a promotion pull request that was merged is noticed. Null checks nothing; a failure is ignored.
    /// </summary>
    public Func<CancellationToken, Task>? ReleaseCheck { get; init; }

    /// <summary>
    /// Puts published tasks whose open pull request conflicts with main back in the pool (ADR 0227). Called with the run id
    /// every <see cref="ConflictCheckInterval"/> while the run is alive. Null checks nothing; a failure is ignored.
    /// </summary>
    public Func<string, CancellationToken, Task>? ConflictCheck { get; init; }

    /// <summary>
    /// Closes queued published tasks whose pull request is merged and takes them out of the pool. Gets the task
    /// ids to look at and whether only tasks with auto-merge on count. Called on the loop turn (auto-merge only, every
    /// <see cref="MergedCheckInterval"/>) and for a task right before it would start. Null checks nothing; a failure is ignored.
    /// </summary>
    public Func<IReadOnlyCollection<string>, bool, CancellationToken, Task<IReadOnlyList<string>>>? MergedCheck { get; init; }

    /// <summary>
    /// Called for a task right before it would start. True when its CI rework is out of date (a person pushed a fix) and the
    /// task was taken out of the queue; no run starts. Null checks nothing; a failure is ignored.
    /// </summary>
    public Func<string, CancellationToken, Task<bool>>? CiReworkCheck { get; init; }

    /// <summary>Like <see cref="MergedCheck"/> for tasks that run now. It closes the merged ones and returns their ids; the pool stops their runs.</summary>
    public Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlyList<string>>>? RunningMergedCheck { get; init; }

    /// <summary>
    /// ADR 0261: renews the leases of the tasks this machine holds in an HTTP task source, delivers their pending events, and returns the
    /// ids of tasks whose claim was lost or withdrawn (they are closed, their branch is kept). Called every <see cref="SourceClaimInterval"/>
    /// while the run is alive and before a task starts; a run that has stopped never calls it, so no lease is renewed. Null does nothing.
    /// </summary>
    public Func<CancellationToken, Task<IReadOnlyList<string>>>? SourceClaimCheck { get; init; }

    /// <summary>How often <see cref="SourceClaimCheck"/> runs on the loop turn.</summary>
    public TimeSpan SourceClaimInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>How often <see cref="MergedCheck"/> looks at the queued auto-merge tasks on the loop turn.</summary>
    public TimeSpan MergedCheckInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>How often <see cref="ConflictCheck"/> looks at the pull requests.</summary>
    public TimeSpan ConflictCheckInterval { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Fetches the base branch when a run starts. Returns a warning text when it failed (the run goes on, the warning is a
    /// pool event) and null when it worked or is switched off. Null fetches nothing.
    /// </summary>
    public Func<CancellationToken, Task<string?>>? FetchBase { get; init; }

    /// <summary>Tells an outside tool when a task reaches a final state (the project webhook). Null sends nothing.</summary>
    public Notifications.ITaskNotifier? Notifier { get; init; }

    /// <summary>Runs the project's <c>sync.onChange</c> command when a task with an external id changes state. Null runs nothing.</summary>
    public Autopilot.Core.Sync.ITaskSyncPublisher? Sync { get; init; }
}
