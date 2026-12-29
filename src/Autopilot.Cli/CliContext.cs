using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Jobs;
using Autopilot.Core.Scheduling;

namespace Autopilot.Cli;

/// <summary>Streams and replaceable parts for one CLI invocation. Tests swap the agent runner and the gate.</summary>
public sealed record CliContext(TextReader In, TextWriter Out, TextWriter Error)
{
    /// <summary>Builds the agent runner. Null means Claude Code headless.</summary>
    public Func<IAgentRunner>? RunnerFactory { get; init; }

    /// <summary>The Claude config folder whose sessions <c>eval</c> deletes when it ends. Null means <c>CLAUDE_CONFIG_DIR</c> or <c>~/.claude</c>.</summary>
    public string? ClaudeConfigFolder { get; init; }

    /// <summary>The <c>--model</c> and <c>--effort</c> flags of the command. Null means no flags.</summary>
    public Core.Models.CliModelSelection? ModelSelection { get; init; }

    /// <summary>The gate. Null means <see cref="MergeGate.Evaluate"/>.</summary>
    public Func<GateInput, AutopilotConfig, GateDecision>? EvaluateGate { get; init; }

    /// <summary>Gate facts collector. Null means <see cref="GateFactsCollector"/>.</summary>
    public Func<AutopilotConfig, IGateFactsCollector>? FactsCollectorFactory { get; init; }

    /// <summary>Runs <c>gh</c> for <c>pool integration review</c> and <c>merge</c>. Null means the real program.</summary>
    public Func<string, IReadOnlyList<string>, CancellationToken, Task<Core.Process.ProcessResult>>? IntegrationRun { get; init; }

    /// <summary>Folder for worktrees. Null means the per-user default outside the project.</summary>
    public string? WorktreeRoot { get; init; }

    /// <summary>The operating system's scheduler for <c>schedule</c>. Null means Task Scheduler on Windows, crontab elsewhere.</summary>
    public IScheduler? Scheduler { get; init; }

    /// <summary>The Claude app's scheduled-tasks folder for <c>schedule import</c>. Null means <c>~/.claude/scheduled-tasks</c>.</summary>
    public string? ClaudeTasksFolder { get; init; }

    /// <summary>Where <c>schedule tick</c> reads events from. Null means the workspace's task history and run tables; tests give a fake.</summary>
    public Autopilot.Core.Scheduling.IScheduleEventSource? ScheduleEvents { get; init; }

    /// <summary>Starts detached jobs. Null means a real detached process.</summary>
    public IJobLauncher? JobLauncher { get; init; }

    /// <summary>Stops a job's process. Null means a real process-tree kill.</summary>
    public IProcessKiller? ProcessKiller { get; init; }

    /// <summary>Tells whether a process id is alive (stale locks, dead jobs). Null means ask the operating system.</summary>
    public Func<int, bool>? IsProcessAlive { get; init; }

    /// <summary>When a process started, for <c>pool status</c>; the operating system when null (tests replace it).</summary>
    public Func<int, DateTimeOffset?>? ProcessStartedAt { get; init; }

    /// <summary>How often a triage job that joined another triage looks at it. Null means 2 seconds.</summary>
    public TimeSpan? JoinPollInterval { get; init; }

    /// <summary>The clock and the wait of a job parked at the usage limit. Null means the system clock and <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.</summary>
    public TimeProvider? Clock { get; init; }

    /// <summary>How a parked job waits for the usage limit's reset. Null means a real delay.</summary>
    public Func<TimeSpan, Task>? UsageLimitDelay { get; init; }

    /// <summary>The program that scheduled and detached runs start, as file and leading arguments. Null means this program.</summary>
    public (string File, IReadOnlyList<string> Arguments)? Program { get; init; }

    /// <summary>Runs a program with <c>--version</c> for the check of scheduled jobs (tests pass a fake). Null means start the program; doctor skips the check when it may not start programs.</summary>
    public Func<string, CancellationToken, Task<Core.Process.ProcessResult>>? ProgramVersionRun { get; init; }

    /// <summary>Tells whether a program file exists (tests pass a fake). Null means ask the file system.</summary>
    public Func<string, bool>? FileExists { get; init; }

    /// <summary>Where <c>ui install</c> writes: the user's home and roaming application data folders. Null means the real ones.</summary>
    public (string Home, string AppData)? UserFolders { get; init; }

    /// <summary>Which autostart system <c>ui install</c> uses. Null means the one of this operating system.</summary>
    public Commands.AutostartSystem? AutostartSystem { get; init; }

    /// <summary>Runs the system commands of <c>ui install</c> (systemctl, launchctl). Null means start the process.</summary>
    public Func<string[], Task<int>>? RunSystemCommand { get; init; }

    /// <summary>The main process of the systemd unit of <c>ui install</c>. Null means ask systemctl.</summary>
    public Func<int?>? UnitMainPid { get; init; }

    /// <summary>Tells whether a UI answers on a port of this machine (<c>ui status</c>). Null means try to connect.</summary>
    public Func<int, bool>? IsPortInUse { get; init; }

    /// <summary>How long <c>ui restart</c> waits for the old UI to exit. Null means 30 seconds.</summary>
    public TimeSpan? UiStopTimeout { get; init; }

    /// <summary>False skips the dotnet, git and claude version checks in doctor (tests never start claude).</summary>
    public bool DoctorChecksTools { get; init; } = true;

    /// <summary>Tells whether this process runs inside an app container (a redirected %LOCALAPPDATA%). Null checks the real process.</summary>
    public Func<bool>? AppContainerDetector { get; init; }

    /// <summary>What <c>project add --detect</c> uses to look at a folder. Null means the real analyzer and the git history reader.</summary>
    public Func<string, CancellationToken, Task<Core.Analysis.ProjectDetection>>? Detector { get; init; }

    /// <summary>Tells whether questions may be asked on <see cref="In"/>. Null means yes, unless it is a redirected console input.</summary>
    public Func<bool>? IsInputInteractive { get; init; }

    /// <summary>Test seams for the Azure DevOps commands (fake HTTP handler, token). Null means the real ones.</summary>
    public Autopilot.AzureDevOps.AzureDevOpsModuleOptions? AzureDevOps { get; init; }

    /// <summary>A client for the <c>ado pr</c> commands (tests pass a fake). Null means the real client of the module.</summary>
    public Autopilot.AzureDevOps.IAzureDevOpsClient? AzureDevOpsClient { get; init; }

    /// <summary>Test seams for <c>update</c> (fake release feed, runner, tool folder). Null means the real ones.</summary>
    public Core.Updates.UpdateOptions? Updates { get; init; }

    /// <summary>The HTTP handler of <c>notify test</c> (tests pass a fake). Null means the real network.</summary>
    public HttpMessageHandler? WebhookHandler { get; init; }

    /// <summary>The adapter <c>feedback confirm</c> sends through (tests pass a fake). Null means none is configured.</summary>
    public Core.Feedback.IFeedbackAdapter? FeedbackAdapter { get; init; }

    /// <summary>Reads the open GitHub issues for the intake. Null: gh, then the public REST API. A test gives a fake.</summary>
    public Core.Intake.IGitHubIssueReader? IssueReader { get; init; }

    /// <summary>Starts git and gh for the github publisher check of doctor. Null: the real process runner. A test gives a fake.</summary>
    public Core.Intake.GhProcessRun? GitHubRun { get; init; }

    /// <summary>Builds the client of the HTTP task source. Null: the real network. A test gives a fake source.</summary>
    public Func<Core.Config.HttpIntakeConfig, Core.Intake.HttpTaskSourceClient>? TaskSourceClient { get; init; }

    /// <summary>Replaces the gh-backed gateway of <c>pool integration feedback</c> (tests).</summary>
    public Core.PullRequests.IPrFeedbackGateway? PrFeedbackGateway { get; init; }

    /// <summary>Reads the review rules of the GitHub base branch for doctor. Null: gh. A test gives a fake.</summary>
    public Core.Intake.IGitHubBranchRulesReader? BranchRulesReader { get; init; }

    /// <summary>Writes to GitHub issues for the write-back (comment, close). Null: gh. A test gives a fake, so no test calls GitHub.</summary>
    public Core.Intake.IGitHubIssueCloser? IssueCloser { get; init; }

    /// <summary>Lists the pull requests for <c>task close</c> and <c>task close-merged</c>. Null: gh, when the remote is GitHub. A test gives a fake, so no test calls GitHub.</summary>
    public Core.Tasks.ITaskPullRequestSource? PullRequests { get; init; }

    public static CliContext FromConsole() => new(Console.In, Console.Out, Console.Error);
}

public static class ExitCodes
{
    public const int Ok = 0;
    public const int Failure = 1;
    public const int Usage = 2;
}
