namespace Autopilot.Core.Config;

/// <summary>
/// Settings of the pool: whether it may run without a person, who answers its questions, what happens
/// after a failure, how much it may spend, how many agents work at once, and where finished work goes.
/// The pool level wins over <see cref="AutopilotConfig.Trust"/>, which stays the project's default.
/// </summary>
public sealed record PoolConfig
{
    /// <summary>When true the pool never waits for a person: the pool master answers questions and classifies failures.</summary>
    public bool Unattended { get; init; }

    /// <summary>Model for every role while the pool runs (a known model id). Unset: falls through to the project.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; init; }

    /// <summary>Effort for every role while the pool runs: low, medium or high. Unset: falls through to the project.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Effort { get; init; }

    /// <summary>
    /// pool.autoStart (default true): in Autopilot mode a task that is put into the pool starts a pool run when none is going and the
    /// pool is not paused (ADR 0204). The run is unattended, under the project's schedule: its limit and stop time.
    /// </summary>
    public bool AutoStart { get; init; } = true;

    public PoolMasterConfig Master { get; init; } = new();

    public PoolFailureConfig OnFailure { get; init; } = new();

    /// <summary>
    /// Categories of question the master never decides: the task is parked for a person and the pool goes on.
    /// Known names are in <see cref="PoolCategories.All"/>.
    /// </summary>
    public IReadOnlyList<string> AlwaysAsk { get; init; } = [.. PoolCategories.All];

    public PoolBudgetConfig Budget { get; init; } = new();

    /// <summary>How many agents work at once, 1 to <see cref="MaxConcurrency"/>. Read again before each task is started.</summary>
    public int Concurrency { get; init; } = 1;

    /// <summary>
    /// When a task waits for a running one: <see cref="PoolOverlapModes.Off"/> (default) never, <see cref="PoolOverlapModes.SerialList"/>
    /// only when both name a hot file from <see cref="SerialPaths"/>, <see cref="PoolOverlapModes.Strict"/> whenever their Paths overlap.
    /// Tasks need not wait for text conflicts: each task takes in the integration head before its gate and resolves them there.
    /// </summary>
    public string Overlap { get; init; } = PoolOverlapModes.Off;

    /// <summary>
    /// The hot files of the serial-list mode: tasks that both name one of them do not run together. For files that
    /// clash without a text conflict, such as numbered migrations. Empty by default.
    /// </summary>
    public IReadOnlyList<string> SerialPaths { get; init; } = [];

    public IntegrationConfig Integration { get; init; } = new();

    /// <summary>
    /// pool.startCommand (ADR 0293): the plain name of a script directly in the project's folder in the Autopilot workspace (a regular
    /// file, not a link) that starts this project's pool. Every automatic start (update, auto-start, watchdog, the resume
    /// after a usage limit) runs it in the repository folder instead of the plain <c>pool run</c>, so the environment the script
    /// sets is kept. Never a command line, never taken from the repository's settings. Unset: the pool restarts without the environment of the earlier run, and the output says so.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? StartCommand { get; init; }

    public PoolRetryConfig Retry { get; init; } = new();

    public PoolTriageConfig Triage { get; init; } = new();

    public PoolResourceConfig Resources { get; init; } = new();

    public const int MaxConcurrency = 4;

    public const int DefaultSelfCheckMinutes = 20;

    public const int MinSelfCheckMinutes = 5;

    /// <summary>How often the pool checks itself while Autopilot mode is on, in minutes. Default 20, at least 5.</summary>
    public int SelfCheckMinutes { get; init; } = DefaultSelfCheckMinutes;

    /// <summary>
    /// pool.maxWaitingForYou: while this many tasks or more wait for a person (the "You" group of
    /// <see cref="Autopilot.Core.Pool.PoolWaiting"/>), the pool starts no new task; running ones finish. 0 (default) is off.
    /// </summary>
    public int MaxWaitingForYou { get; init; }

    /// <summary>
    /// pool.maxTasksInFlight (ADR 0272): above 0, the slots count agent steps only. A task in the merge gate holds no slot, and
    /// no new task starts while this many tasks are in flight (holding a slot or in the gate). 0 (default) is off: a task keeps
    /// its slot through the gate. It needs the gate's machine-wide test limit (<c>gate.maxConcurrentTestSteps</c>).
    /// </summary>
    public int MaxTasksInFlight { get; init; }

    public const int DefaultTaskSignalNoCommitHours = 3;

    public const int MinTaskSignalNoCommitHours = 1;

    /// <summary>
    /// A running task with no new commit on its branch for this many hours gets a "no-commit" task signal (ADR 0054).
    /// Default 3, at least 1.
    /// </summary>
    public int TaskSignalNoCommitHours { get; init; } = DefaultTaskSignalNoCommitHours;
}

/// <summary>The values of <c>pool.overlap</c>.</summary>
public static class PoolOverlapModes
{
    public const string Off = "off";
    public const string SerialList = "serial-list";
    public const string Strict = "strict";

    public static IReadOnlyList<string> All { get; } = [Off, SerialList, Strict];
}

/// <summary>
/// How busy the machine may be before the pool starts one more agent. Over a limit the next task stays queued
/// ("machine busy") and is looked at again; it is never marked blocked. The first agent always starts, so a busy machine
/// slows the pool down but never stops it. A limit of 100 turns that check off.
/// </summary>
public sealed record PoolResourceConfig
{
    public const int DefaultMaxCpuPercent = 75;

    public const int DefaultMaxMemoryPercent = 80;

    /// <summary>No new agent starts while the machine's CPU use, averaged over the last 45 s, is above this percent, 1 to 100.</summary>
    public int MaxCpuPercent { get; init; } = DefaultMaxCpuPercent;

    /// <summary>No new agent starts while the machine's memory use is above this percent, 1 to 100.</summary>
    public int MaxMemoryPercent { get; init; } = DefaultMaxMemoryPercent;
}

public sealed record PoolTriageConfig
{
    /// <summary>How many queued tasks are triaged at the same time, in the background while the pool works. At least 1.</summary>
    public int Concurrency { get; init; } = 3;
}

public sealed record PoolRetryConfig
{
    /// <summary>
    /// When true (the default) a retry continues from the previous attempt's kept branch, merged with the
    /// current base, and its prompt carries the earlier findings. False starts every attempt clean.
    /// </summary>
    public bool Continue { get; init; } = true;

    /// <summary>
    /// When true (the default, and only with <see cref="Continue"/>) Claude Code keeps the conversation of an
    /// implementer run on disk, and a run that was interrupted is resumed. False keeps no conversation.
    /// </summary>
    public bool ResumeSession { get; init; } = true;
}

public sealed record PoolMasterConfig
{
    public bool Enabled { get; init; } = true;

    /// <summary>Claude Code model name or alias for the master. Null means Claude Code's default.</summary>
    public string? Model { get; init; }

    /// <summary>
    /// The master makes at most this many decisions in any <see cref="DecisionWindowHours"/> (a sliding window).
    /// At the limit a task stays queued and waits; it is not parked.
    /// </summary>
    public int MaxDecisions { get; init; } = 100;

    /// <summary>The length of the sliding window of <see cref="MaxDecisions"/>, in hours.</summary>
    public int DecisionWindowHours { get; init; } = 6;

    /// <summary>
    /// The old key of the limit, once per pool run. A file that still has it keeps its number as the limit of the
    /// window; nothing writes it any more.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxDecisionsPerRun { get; init; }

    /// <summary>The limit that counts: the old key when a file still has it, else <see cref="MaxDecisions"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int DecisionLimit => MaxDecisionsPerRun ?? MaxDecisions;

    /// <summary>The sliding window of <see cref="DecisionLimit"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public TimeSpan DecisionWindow => TimeSpan.FromHours(DecisionWindowHours);

    /// <summary>
    /// The old place of Autopilot mode. The mode is now one switch for the whole workspace
    /// (<c>WorkspaceSettings.AutopilotMode</c>); this key counts only while that switch was never set, and the pool
    /// moves it to the workspace and removes it from the file when it starts (D-038). Nothing writes it any more.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool AnswerHumanQuestions { get; init; }

    /// <summary>Categories that stay with a person even when <see cref="AnswerHumanQuestions"/> is on.</summary>
    /// <remarks>
    /// Reading an unset list gives every category; <see cref="StayHumanIsSet"/> tells whether the project wrote one. In
    /// Autopilot mode an unset list is secrets and paid (ADR 0214): use <see cref="PoolCategories.EffectiveStayHuman"/>.
    /// </remarks>
    public IReadOnlyList<string> StayHuman
    {
        get => _stayHuman ?? PoolCategories.DefaultStayHuman;
        init => _stayHuman = value;
    }

    private readonly IReadOnlyList<string>? _stayHuman;

    /// <summary>True when the project's file names its own <c>stayHuman</c> list.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool StayHumanIsSet => _stayHuman is not null;
}

public sealed record PoolFailureConfig
{
    /// <summary>How many times a task that failed for its own reasons is tried again with the master's notes.</summary>
    public int Retries { get; init; } = 1;

    /// <summary>What happens after the last retry. Only "park" exists.</summary>
    [PlannedSetting("Only \"park\" exists and it is only checked when the file is read.")]
    public string Then { get; init; } = PoolFailureActions.Park;

    /// <summary>How long the pool stays paused after an infrastructure failure, in minutes.</summary>
    public int PauseMinutes { get; init; } = 30;

    /// <summary>The most any kind of failure may be tried again.</summary>
    public const int MaxRetries = 3;

    /// <summary>
    /// The retry table: rows by <see cref="StepFailureKind"/> name in camel case (<c>testFailure</c>, <c>network</c>), each
    /// overriding the defaults of its kind. Without a row a kind uses <see cref="Retries"/> and <see cref="PauseMinutes"/>,
    /// except the goal check, which already loops inside the run within its caps and defaults to no retry, and the two free
    /// kinds (<c>helperFailure</c> 2, <c>transientLock</c> 2), whose tries never use the task's retries.
    /// </summary>
    public IReadOnlyDictionary<string, StepRetryPolicy> Steps { get; init; } = new Dictionary<string, StepRetryPolicy>();

    /// <summary>The key of a kind in <see cref="Steps"/>.</summary>
    public static string KeyOf(StepFailureKind kind) => char.ToLowerInvariant(kind.ToString()[0]) + kind.ToString()[1..];

    /// <summary>The tries of a failed helper run (master or triage) after the first one, by default.</summary>
    public const int DefaultHelperRetries = 2;

    /// <summary>The tries of a task after a held file or git lock, by default.</summary>
    public const int DefaultTransientLockRetries = 2;

    /// <summary>
    /// How many free pauses in a row a failed helper run (master or triage) may cause for one task, 0 to 10.
    /// One more parks the task with the HelperFailed code, which the re-check puts back.
    /// </summary>
    public int MaxHelperPauses { get; init; } = 3;

    /// <summary>The most <see cref="MaxHelperPauses"/> may be.</summary>
    public const int MaxHelperPausesLimit = 10;

    /// <summary>
    /// The pauses before the free tries of a kind that does not use the task's retries: before the first try again,
    /// the second, and so on; the last one repeats. Jitter is added on top by the pool.
    /// </summary>
    public static IReadOnlyList<TimeSpan> FreeRetryWaits(StepFailureKind kind) => kind switch
    {
        StepFailureKind.TransientLock => [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)],
        _ => [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)],
    };

    /// <summary>Whether a kind is tried again without using the task's retries.</summary>
    public static bool IsFree(StepFailureKind kind) => kind is StepFailureKind.HelperFailure or StepFailureKind.TransientLock;

    /// <summary>The numbers for a kind: its row where set, else the default of the kind.</summary>
    public ResolvedStepPolicy PolicyFor(StepFailureKind kind)
    {
        StepRetryPolicy? row = null;
        Steps?.TryGetValue(KeyOf(kind), out row);
        var retries = kind switch
        {
            StepFailureKind.GoalCheck => 0,
            StepFailureKind.HelperFailure => DefaultHelperRetries,
            StepFailureKind.TransientLock => DefaultTransientLockRetries,
            _ => Retries,
        };
        return new ResolvedStepPolicy(row?.Retries ?? retries, row?.WaitMinutes ?? PauseMinutes);
    }

    /// <summary>The highest number of retries any kind that uses the task's retries may use.</summary>
    public int HighestRetries() => Enum.GetValues<StepFailureKind>().Where(k => !IsFree(k)).Max(k => PolicyFor(k).Retries);
}

public static class PoolFailureActions
{
    public const string Park = "park";
}

public sealed record PoolBudgetConfig
{
    /// <summary>Most agent runs (implement attempts and master calls) in 24 hours. Null means no limit.</summary>
    public int? MaxAgentRuns { get; init; }

    /// <summary>Not active: the usage readings only choose the Claude sign-in (ADR 0331), so this stops nothing. It is kept for later.</summary>
    public int StopAtUsagePercent { get; init; } = 80;

    /// <summary>
    /// The budget of one task: most work runs (implement, retry and research) since its budget started.
    /// When it is used up the master chooses a final outcome once. Null means no run limit.
    /// </summary>
    public int? TaskRuns { get; init; } = 8;

    /// <summary>
    /// The budget of one task in hours since its first work run. When it is over, the master chooses a final outcome once.
    /// Null means no time limit.
    /// </summary>
    public int? TaskHours { get; init; } = 24;
}

/// <summary>
/// Task PRs go into an integration branch, never into the base branch. The pool merges a task there only
/// after build and tests pass. A person merges the final PR.
/// </summary>
public sealed record IntegrationConfig
{
    public bool Enabled { get; init; } = true;

    /// <summary>Branch name, for example <c>integration/nightly</c>. <c>{date}</c> becomes yyyyMMdd. Empty means <c>integration/{date}</c>.</summary>
    public string? Branch { get; init; }

    /// <summary>The branch the final PR targets. Null means the project's <c>baseBranch</c>.</summary>
    public string? BaseBranch { get; init; }

    /// <summary>How the final PR is opened. Only "draft" exists: a person marks it ready and merges it.</summary>
    [PlannedSetting("Only \"draft\" exists and it is only checked when the file is read.")]
    public string FinalPr { get; init; } = "draft";

    /// <summary>
    /// What is checked after a task is merged. "changed" (default) skips build and tests when the merge result is
    /// exactly the tree the task's own gate already checked in full (the integration branch had not moved).
    /// "always" builds and tests after every merge.
    /// </summary>
    public string Verify { get; init; } = IntegrationVerifyModes.Changed;

    public const string BranchPrefix = "integration/";
}

public static class IntegrationVerifyModes
{
    public const string Always = "always";
    public const string Changed = "changed";

    public static IReadOnlyList<string> All { get; } = [Always, Changed];
}

public static class PoolCategories
{
    public const string Secrets = "secrets";
    public const string StoredData = "stored-data";
    public const string Contracts = "contracts";
    public const string Paid = "paid";
    public const string Settings = "settings";
    public const string Rules = "rules";

    /// <summary>The category a question gets when it is none of the above.</summary>
    public const string Other = "other";

    public static IReadOnlyList<string> All { get; } = [Secrets, StoredData, Contracts, Paid, Settings, Rules];

    /// <summary>Categories a person keeps in Autopilot mode unless the project says otherwise.</summary>
    public static IReadOnlyList<string> DefaultStayHuman { get; } = [.. All];

    /// <summary>What stays with a person in Autopilot mode when the project sets no list (ADR 0214).</summary>
    public static IReadOnlyList<string> AutopilotStayHuman { get; } = [Secrets, Paid];

    /// <summary>
    /// The one place that decides which categories stay with a person: the project's own list when it has one, else
    /// secrets and paid in Autopilot mode, else every category.
    /// </summary>
    public static IReadOnlyList<string> EffectiveStayHuman(PoolMasterConfig master, bool autopilotMode)
    {
        ArgumentNullException.ThrowIfNull(master);
        return master.StayHumanIsSet ? master.StayHuman : autopilotMode ? AutopilotStayHuman : DefaultStayHuman;
    }

    /// <summary>True when the list keeps a category with a person beyond secrets and paid.</summary>
    public static bool CoversMoreThanAutopilotDefault(IEnumerable<string> stayHuman) =>
        stayHuman.Any(c => !AutopilotStayHuman.Contains(c, StringComparer.OrdinalIgnoreCase));
}
