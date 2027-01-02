using System.Text.Json;
using Autopilot.Core.Config;

namespace Autopilot.Core;

// ---------- Work items ----------

/// <summary>A task. Url, State and AssignedTo are filled by sources that have them (a tracker), null otherwise.</summary>
public sealed record WorkItem(string Id, string Title, string Body, IReadOnlyList<string> Labels, string? Url = null, string? State = null, string? AssignedTo = null, string? Iteration = null)
{
    /// <summary>The stored images the description refers to (see <see cref="Tasks.TaskAttachments"/>); null or empty: none.</summary>
    public IReadOnlyList<WorkItemImage>? Images { get; init; }

    /// <summary>The addresses of images of the description that could not be read from the tracker; null: none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? UnreadImages { get; init; }

    /// <summary>
    /// True when the tracker says the work is finished: the item's state is one of the done states the project configured
    /// for its tracker (ADR 0078). Such an item can still be opened, but it is not triaged and the pool does not run it.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Finished { get; init; }

    /// <summary>The id of the item's parent in the tracker (an epic or a feature); null when it has none or the source does not say.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ParentId { get; init; }

    /// <summary>The tracker's type of the item in lower case ("epic", "feature", "bug"); null when the source does not say.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ItemType { get; init; }

    /// <summary>The comments of the tracker item that were cut or left out of <see cref="Body"/>; null or empty: none (ADR 0215).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<CutComment>? CutComments { get; init; }

    /// <summary>
    /// What a person (or the pool master) wrote on the task after its last implementer run, oldest first (ADR 0268). Set by the
    /// pipeline; prompts show it as "A person sent this back". Never filled from a tracker. Null or empty: none.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string>? PersonNotes { get; init; }

    /// <summary>True when the implementer is asked for proof of the change (a UI task, ADR 0159). Set by the pipeline from the Spec rule; it is not part of the task.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ProofRequested { get; init; }
}

/// <summary>
/// A comment of a tracker item that did not reach the task text whole. <paramref name="Newest"/> is true when it is the newest
/// comment or newer than a comment that was kept whole: such a comment may hold the limits and exceptions.
/// </summary>
public sealed record CutComment(string Author, string Date, int LeftOut, bool Newest)
{
    /// <summary>The warning line printed by triage and implement.</summary>
    public string Warning(string itemId) =>
        $"{itemId}: warning: the comment of {Author} from {Date} was cut, {LeftOut} characters were left out" + (Newest ? " (one of the newest comments)." : ".");

    /// <summary>The reason triage gives when a newest comment was cut.</summary>
    public string NeedsHumanReason =>
        $"The comment of {Author} from {Date} was cut ({LeftOut} characters left out), so the limits or exceptions at its end may be missing. Split the comment into shorter ones or shorten it.";
}

/// <summary>An image of a description: the name the text uses after <c>attachment:</c> and the file on this computer.</summary>
public sealed record WorkItemImage(string Name, string Path)
{
    /// <summary>The address the description uses for the image, for a tracker's image; null for <c>attachment:&lt;name&gt;</c>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Address { get; init; }

    /// <summary>What the description writes for this image.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Reference => Address ?? $"attachment:{Name}";
}

public enum TriageLabel
{
    AgentReady,
    NeedsHuman,
}

/// <summary>
/// What a task asks for. <see cref="Change"/> is a change of the code (the default). <see cref="Investigate"/> is a question
/// to answer first: a read-only investigation writes a report and then decides what happens to the task (ADR 0133).
/// </summary>
public enum TaskKind
{
    Change,
    Investigate,
}

public enum RiskLevel
{
    Low,
    Medium,
    High,
}

/// <summary>
/// What triage decided. For a needs-human item, <paramref name="Options"/> are the answers a person can pick
/// and <paramref name="Recommended"/> is the 1-based number of the one triage recommends (null when it has
/// none). Both are null in results stored before they existed; see <c>TriageQuestion</c> for those.
/// <paramref name="Topic"/> is what a needs-human question is about, one of <c>PoolCategories</c> (or "other");
/// the pool master's always-ask check uses it. <paramref name="WritePaths"/> are the globs the change is expected
/// to write; the pool uses them to run tasks with disjoint paths together. Both are null in older results.
/// <paramref name="Slices"/> is the ordered slice plan of a big agent-ready task (2 to 6 vertical slices, run one
/// after another on one branch), null when the task runs as one piece. <paramref name="ReviewEachSlice"/> asks
/// for a review after every slice instead of once after the last. <paramref name="AcceptanceTests"/> are the person's
/// own acceptance tests, passed through unchanged; <paramref name="AcceptanceCriteria"/> are always triage's own.
/// <paramref name="OptionActions"/> says, for each option, what saving it does (see <see cref="Tasks.OptionAction"/>);
/// null or a missing entry means keep. <paramref name="OptionProjects"/> says, for each option, the related project (a key of the
/// project's <c>related</c> list) whose task a <c>close-and-follow-up</c> option creates; an empty entry means a task for a person here.
/// <paramref name="TaskPaths"/> are the globs this one task may change, set only when the
/// task text clearly limits the change (ADR 0061); the merge gate rejects a change outside them. Null or empty means no limit.
/// </summary>
public sealed record TriageResult(
    TriageLabel Label,
    string Reason,
    IReadOnlyList<string> AcceptanceCriteria,
    RiskLevel Risk,
    IReadOnlyList<string>? Options = null,
    int? Recommended = null,
    string? Topic = null,
    IReadOnlyList<string>? WritePaths = null,
    IReadOnlyList<TriageSlice>? Slices = null,
    bool ReviewEachSlice = false,
    IReadOnlyList<string>? AcceptanceTests = null,
    bool AlreadyDone = false,
    IReadOnlyList<string>? OptionActions = null,
    IReadOnlyList<string>? TaskPaths = null,
    IReadOnlyList<string>? OptionProjects = null)
{
    /// <summary>How many slices the plan has; 1 for a task without a plan.</summary>
    public int SliceCount => Slices is { Count: > 1 } s ? s.Count : 1;

    /// <summary>
    /// <see cref="TaskKind.Investigate"/> when the task is a question to investigate before anything is decided. Its label is
    /// <c>needs-human</c> until the investigation has run, so a build without the investigation never runs it as a change.
    /// Not set (<see cref="TaskKind.Change"/>) in results stored before the field existed.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public TaskKind Kind { get; init; }

    /// <summary>
    /// The numbers (1-based) of the acceptance tests a recorded answer asks to remove. Only a proposal: no code removes a test
    /// until a person or the pool master confirms it in the Inbox. Null when triage proposes nothing.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<int>? RemoveAcceptanceTests { get; init; }

    /// <summary>The branch the code was read on for this answer; null in older results and when no code was read.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReadBranch { get; init; }

    /// <summary>The commit of <see cref="ReadBranch"/> that was read.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReadCommit { get; init; }

    /// <summary>Whether the item's own text says what is asked, where and what is expected. <see cref="DescriptionQuality.Ok"/> in older results.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public DescriptionQuality DescriptionQuality { get; init; }

    /// <summary>One line: why the text was judged that way.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DescriptionQualityReason { get; init; }

    /// <summary>Set only when <see cref="DescriptionQuality"/> is <see cref="DescriptionQuality.Poor"/> (ADR 0156).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TriageDetail? DetailedDescription { get; init; }

    /// <summary>
    /// How the task was understood, in plain words for a person who reads the tracker item (ADR 0137). Optional: a result without it
    /// is shown with <see cref="Reason"/> in its place.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Understanding { get; init; }

    /// <summary>What is planned, a short list of steps (ADR 0137). Optional: the titles of the slice plan stand in for it.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Plan { get; init; }

    /// <summary>How to check the result by hand or by test, a short list (ADR 0137). Optional: the acceptance tests, then the criteria, stand in for it.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Testing { get; init; }

    /// <summary>
    /// Set by code: triage gave <see cref="Risk"/> after it was told that the rating decides whether the change of a security task is
    /// held (ADR 0345). False in results stored before the field existed, in those of an investigation and when the rule was not in
    /// the prompt; a low rating then says nothing about the hold.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RatedForHold { get; init; }

    /// <summary>
    /// Set by code, never read from the model as is (ADR 0056): the hash of the task text that had passed the gate, when
    /// triage was shown that text and answered that this one asks for the same scope. Null in every other case.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SameScopeAs { get; init; }
}

/// <summary>One vertical slice of a slice plan: a thin end-to-end change that builds, passes its tests and adds behaviour a test proves.</summary>
public sealed record TriageSlice(string Title, string Description);

/// <summary>Triage's judgement of the item's own text, apart from whether an agent can do it (ADR 0156).</summary>
public enum DescriptionQuality
{
    Ok,
    Poor,
}

/// <summary>
/// The detailed description triage writes for a badly described item (ADR 0156): what is asked, what the code shows, the expected
/// behaviour and the points it is not sure about. It is triage's reading, never the person's words.
/// </summary>
public sealed record TriageDetail(string Asked, IReadOnlyList<string> Context, IReadOnlyList<string> Expected, IReadOnlyList<string> OpenPoints);

/// <summary>
/// An implementer's answer that the current slice is too big: <paramref name="Slices"/> replace the current slice and all
/// later ones (a split), <paramref name="Reason"/> is why. Slices already done are never changed.
/// </summary>
public sealed record SliceReplan(string Reason, IReadOnlyList<TriageSlice> Slices);

/// <summary>One place in the code that shows the goal of a slice is met: a file of the worktree, a 1-based line, and what it shows.</summary>
public sealed record AlreadyDoneEvidence(string File, int Line, string Text);

/// <summary>
/// The implementer's optional <c>alreadyDone</c>: it made no change because the goal of the slice is already met by earlier
/// work. The harness never takes it as it is: <see cref="Evidence"/> is re-checked against the files, and the build and tests
/// must pass.
/// </summary>
public sealed record SliceAlreadyDone(string Reason, IReadOnlyList<AlreadyDoneEvidence> Evidence);

public interface IWorkItemSource
{
    Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct);
    Task<WorkItem?> GetAsync(string id, CancellationToken ct);

    /// <summary>Stores the triage outcome where a person can see it (a file, a tag, a comment).</summary>
    Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct);
}

/// <summary>An image read from the tracker: its bytes and the type the bytes show (never what the server said).</summary>
public sealed record TrackerImage(byte[] Content, string ContentType);

/// <summary>
/// A source that can read the images of its items' descriptions. The images need the tracker's sign-in, so the browser never
/// asks the tracker itself: the web UI asks the source, which sends the credential only to the tracker's own host.
/// </summary>
public interface ITrackerImages
{
    /// <summary>The image at <paramref name="url"/>, or null when the address is not an image of this tracker.</summary>
    Task<TrackerImage?> ReadImageAsync(string url, CancellationToken ct);
}

/// <summary>
/// A source that knows the parents of its items (ADR 0094). The parents are read only and never listed as open work:
/// they only become group rows of the task tree.
/// </summary>
public interface IWorkItemGroups
{
    /// <summary>
    /// The ancestors (parent, its parent and so on) of <paramref name="items"/> that are not among them, each with its
    /// own <see cref="WorkItem.ParentId"/>. Reads the tracker, writes nothing.
    /// </summary>
    Task<IReadOnlyList<WorkItem>> ListAncestorsAsync(IReadOnlyList<WorkItem> items, CancellationToken ct);
}

// ---------- Agent runs ----------

public sealed record AgentRunRequest(
    AgentRole Role,
    string WorkingDirectory,
    string SystemPrompt,
    string Prompt,
    RoleConfig RoleConfig,
    IReadOnlyList<string> WritablePaths,
    /// <summary>JSON schema text for structured output, or null for free text.</summary>
    string? OutputJsonSchema,
    /// <summary>Folder for this run's files: policy, settings, logs. Must be outside the worktree.</summary>
    string RunDirectory,
    /// <summary>
    /// Extra glob patterns the agent may never write, on top of <see cref="Gate.MergeGate.ProtectedPaths"/>.
    /// The pipeline passes the config's risk paths here, so build files, settings and auth code are read-only.
    /// </summary>
    IReadOnlyList<string>? ProtectedPaths = null,
    /// <summary>
    /// MCP servers for this run, by name. The runner writes them to the run's mcp.json (used with
    /// --strict-mcp-config). Null or empty means no MCP server, and every <c>mcp__*</c> tool is denied.
    /// </summary>
    IReadOnlyDictionary<string, McpServerSpec>? McpServers = null,
    /// <summary>
    /// The configured build and test command lines the hook allows exactly as written (see
    /// <see cref="Policy.ToolPolicy.ConfiguredCommands"/>). The pipeline sets them for the implementer only.
    /// </summary>
    IReadOnlyList<string>? ConfiguredCommands = null,
    /// <summary>The resolved model for this run (flag, task label, pool, project or default). Null: the runner's own choice.</summary>
    string? Model = null,
    /// <summary>The resolved effort for this run. Null: the runner's own choice.</summary>
    string? Effort = null,
    /// <summary>
    /// The id (a UUID) under which the agent keeps this conversation on disk, so a run that is interrupted can be
    /// resumed. Null keeps nothing.
    /// </summary>
    string? SessionId = null,
    /// <summary>True continues the stored conversation of <see cref="SessionId"/>; false starts it under that id.</summary>
    bool ResumeSession = false,
    /// <summary>
    /// Files outside the worktree the agent may open with the Read tool, and nothing else: the images of the work
    /// item. The pipeline fills it; null or empty means no file outside the worktree.
    /// </summary>
    IReadOnlyList<string>? ReadableFiles = null,
    /// <summary>Absolute folders outside the worktree the file tools may read and write (a scheduled prompt's extra write folders).</summary>
    IReadOnlyList<string>? ExtraFolders = null,
    /// <summary>Extra environment for the child process, added after the allow-list. Null: none.</summary>
    AgentEnvironment? Environment = null,
    /// <summary>Absolute folders outside the worktree the file tools may only read (a scheduled run's own project run folders).</summary>
    IReadOnlyList<string>? ReadOnlyFolders = null,
    /// <summary>Most uses of a shell command line in this run (see <see cref="Policy.ToolPolicy.CommandLimits"/>). Null: no cap.</summary>
    IReadOnlyDictionary<string, int>? CommandLimits = null,
    /// <summary>See <see cref="Policy.ToolPolicy.GateOnlyTestCommand"/>.</summary>
    string? GateOnlyTestCommand = null,
    /// <summary>See <see cref="Policy.ToolPolicy.GuardedTestCommand"/>.</summary>
    string? GuardedTestCommand = null,
    /// <summary>The name of the Claude Code sign-in this run must use (ADR 0074): a resumed session keeps the sign-in that started it. Null: the runner takes the next one in turn.</summary>
    string? SignIn = null,
    /// <summary>The most money this run may cost, in US dollars; the agent stops when it is reached. Null: no cap.</summary>
    decimal? MaxCostUsd = null,
    /// <summary>See <see cref="Policy.ToolPolicy.SecretFilesReadable"/>.</summary>
    IReadOnlyList<string>? SecretFilesReadable = null,
    /// <summary>The runner of this run (<see cref="Config.RunnerKinds"/>): subscription, api, bedrock or vertex. Null: subscription.</summary>
    string? Runner = null,
    /// <summary>The name of the environment variable that holds the key of an api runner. Never the key. Null: ANTHROPIC_API_KEY.</summary>
    string? ApiKeyVariable = null,
    /// <summary>See <see cref="Policy.ToolPolicy.AllowedUrlHosts"/>.</summary>
    IReadOnlyList<string>? AllowedUrlHosts = null,
    /// <summary>See <see cref="Policy.ToolPolicy.WebFetchHosts"/>.</summary>
    IReadOnlyList<string>? WebFetchHosts = null,
    /// <summary>See <see cref="Policy.ToolPolicy.KnowledgeFolder"/>.</summary>
    string? KnowledgeFolder = null,
    /// <summary>See <see cref="Policy.ToolPolicy.RunConfigFolders"/>.</summary>
    IReadOnlyList<string>? RunConfigFolders = null,
    /// <summary>Names of extra environment variables for this run only (a prompt schedule's setting, ADR 0334), on top of the project's <c>passEnvironment</c>. ANTHROPIC_* and AUTOPILOT_* are never passed. Null: none.</summary>
    IReadOnlyList<string>? PassEnvironment = null,
    /// <summary>See <see cref="Policy.ToolPolicy.TestSlotCommand"/>. Null: full test runs of this agent are not limited.</summary>
    string? TestSlotCommand = null,
    /// <summary>Called when the agent has to wait for a test slot (ADR 0343); the result is disposed when the wait ends. Null: nobody is told.</summary>
    Func<IDisposable>? TestSlotWait = null);

/// <summary>
/// What a run adds to its child's environment: a folder put first on PATH and the full path of the Autopilot program in
/// the variable <c>AUTOPILOT</c> (a scheduled run calls the CLI of the build that runs it).
/// </summary>
public sealed record AgentEnvironment(string? PathPrefix, string? AutopilotPath, string? WorkspaceRoot = null);

/// <summary>A stdio MCP server: the program and its arguments, one argv entry each.</summary>
/// <param name="Command">The program.</param>
/// <param name="Args">One argv entry each.</param>
/// <param name="Env">
/// The <c>env</c> block of the server's <c>.mcp.json</c> entry, names and raw values as written (<c>${VAR}</c> and
/// <c>${VAR:-default}</c> are expanded by <see cref="Mcp.McpEnvironment"/> when the run's mcp.json is written). Null: none.
/// </param>
/// <param name="Context">
/// The <c>AUTOPILOT_*</c> variables of the run that starts a listed project server (ADR 0282): literal values, never expanded, and a name
/// in <paramref name="Env"/> wins. Null for every built-in server.
/// </param>
public sealed record McpServerSpec(string Command, IReadOnlyList<string> Args, IReadOnlyDictionary<string, string>? Env = null, IReadOnlyDictionary<string, string>? Context = null);

public sealed record TokenUsage(long InputTokens, long OutputTokens, long CacheReadInputTokens, long CacheCreationInputTokens)
{
    public static TokenUsage Zero { get; } = new(0, 0, 0, 0);

    public TokenUsage Add(TokenUsage other) => new(
        InputTokens + other.InputTokens,
        OutputTokens + other.OutputTokens,
        CacheReadInputTokens + other.CacheReadInputTokens,
        CacheCreationInputTokens + other.CacheCreationInputTokens);
}

public sealed record AgentRunResult(
    bool Succeeded,
    string ResultText,
    JsonElement? StructuredOutput,
    int Turns,
    TokenUsage Usage,
    TimeSpan Duration,
    string? Model,
    string? Error,
    decimal? CostUsd = null,
    /// <summary>Why a run failed, when the runner knows. Null: only <see cref="Error"/> says, and the text checks apply.</summary>
    AgentFailureKind? Kind = null,
    /// <summary>The size of the context the agent CLI reported for the run, in tokens. Null: not reported (never read it as 0).</summary>
    long? ContextTokens = null,
    /// <summary>The name of the Claude Code sign-in that ran it (ADR 0074). Null: the runner has no sign-ins.</summary>
    string? SignIn = null)
{
    /// <summary>
    /// True when the agent output carried token numbers. A result with all four counts at zero and no context size
    /// reported nothing (a real run always reads some input), so its usage is unknown, not zero.
    /// </summary>
    public bool UsageReported => ContextTokens is not null || Usage is not { InputTokens: 0, OutputTokens: 0, CacheReadInputTokens: 0, CacheCreationInputTokens: 0 };
}

/// <summary>The typed reason of a failed agent run. Not the pool's <c>Autopilot.Core.Pool.FailureKind</c>.</summary>
public enum AgentFailureKind
{
    UsageLimit,
    Auth,
    Timeout,
    Protocol,
    Policy,
    Other,
    /// <summary>A timeout whose last shell calls were all the whole test suite.</summary>
    TestLoop,
    /// <summary>The plan of the sign-in ended or a payment is due (ADR 0348).</summary>
    PlanEnded,
}

public interface IAgentRunner
{
    /// <summary>
    /// What this runner can do. The default declares nothing, so a runner states each capability it has; a caller that
    /// depends on one checks it before the run and does not assume it.
    /// </summary>
    AgentCapabilities Capabilities => AgentCapabilities.None;

    Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct);

    /// <summary>
    /// Deletes what earlier runs stored and nobody can resume any more (ADR 0287). Called after a checkpoint dropped or
    /// replaced a session. Never throws. A runner that stores nothing does nothing.
    /// </summary>
    void SweepSessions()
    {
    }
}

// ---------- Publishing ----------

public sealed record PublishRequest(
    WorkItem WorkItem,
    string BranchName,
    string Diff,
    Gate.GateDecision Decision,
    Evidence Evidence,
    /// <summary>The decision with the facts behind it. Null when only the decision is known.</summary>
    Local.GateReport? Report = null,
    /// <summary>The pull request title (the commit subject). Null keeps the publisher's own wording.</summary>
    string? Title = null,
    /// <summary>Short prose a model wrote for the review guide, from the facts code selected. Null or empty: the code wording is used. It never changes the files the guide lists.</summary>
    string? ReviewGuideWording = null,
    /// <summary>The configured risk paths; the review guide lists files that match them first. Null: none.</summary>
    IReadOnlyList<string>? RiskPaths = null,
    /// <summary>The configured test paths; the review guide lists matching files last. Null: the built-in test name rules only.</summary>
    IReadOnlyList<string>? TestPaths = null,
    /// <summary>Every path the change touches, old names of renamed files included, as the gate read them from git. Null: not known, and the change is never auto-merged.</summary>
    IReadOnlyList<string>? ChangedPaths = null,
    /// <summary>The commit the gate judged (with a renumbered decision record on top, when there is one). Null: not known. A pushed head that is not this commit is never auto-merged.</summary>
    string? HeadCommit = null);

/// <summary>
/// The result of publishing. <paramref name="BranchName"/> is the branch published, when the publisher had to use another name than the request (null: the requested one).
/// <paramref name="AutoMerge"/> is the auto-merge decision (ADR 0235); null when the setting is off or the publisher does not decide.
/// <paramref name="Refused"/> is true when the publisher refused the text because it holds a secret (ADR 0325): nothing was pushed or posted,
/// <paramref name="Error"/> is the reason, and a new attempt would meet the same refusal, so the pool parks the task for a person.
/// </summary>
public sealed record PublishResult(bool Succeeded, string Location, string? Error, string? BranchName = null, PullRequests.AutoMergeDecision? AutoMerge = null, bool Refused = false);

public interface IPublisher
{
    Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct);
}

// ---------- Evidence ----------

public enum ReviewVerdict
{
    Approve,
    RequestChanges,
}

/// <summary>A reviewer finding that code dropped, with the reason. It is not sent to the implementer and not counted; it stays in the report so a rejection can be understood and the reviewer measured.</summary>
public sealed record DroppedFinding(string Finding, string Reason);

/// <summary>
/// The reviewer's verdict. <paramref name="Findings"/> are the blocking ones that survived the evidence filter (blocker or major);
/// <paramref name="Notes"/> are non-blocking remarks, with the minor findings in one summary entry, that go into the draft and never block.
/// <paramref name="AcceptanceTestResults"/> is its confirmed or corrected status per acceptance test (null: none given).
/// <paramref name="Dropped"/> are the findings code dropped (null: none). The verdict is the model's own: the filter never changes it.
/// </summary>
public sealed record ReviewResult(
    ReviewVerdict Verdict,
    IReadOnlyList<string> Findings,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<AtResult>? AcceptanceTestResults = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Notes = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<DroppedFinding>? Dropped = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? PreExisting = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Autopilot.Core.Review.EarlierFindingStatus>? EarlierStatuses = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ChangeRating? Win = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ChangeRating? ShippingRisk = null)
{
    /// <summary>
    /// Set (to the reviewer's short reason) when the change does the opposite of a person's retry note or recorded answer, or an ADR lists
    /// the person's choice as rejected. Such a change is never published as done and never auto-merged. Null otherwise.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ContradictsPerson { get; init; }
}

/// <summary>
/// One of the reviewer's two ratings of a change (ADR 0246): <paramref name="Level"/> is high, medium or low, and
/// <paramref name="Reason"/> is its one line of reason. The win (how much the change gains) and the shipping risk (how risky it is to
/// ship as it stands) are rated apart.
/// </summary>
public sealed record ChangeRating(string Level, string Reason)
{
    public const string High = "high";
    public const string Medium = "medium";
    public const string Low = "low";

    /// <summary>The level in lower case when it is high, medium or low; otherwise null.</summary>
    public static string? NormalizeLevel(string? level) => level?.Trim().ToLowerInvariant() switch
    {
        High => High,
        Medium => Medium,
        Low => Low,
        _ => null,
    };
}

/// <summary>The two ratings of a published change, kept for the task page, the Inbox and the Pool page (ADR 0246). Either may be null when the reviewer gave none.</summary>
public sealed record ChangeRatings(ChangeRating? Win, ChangeRating? ShippingRisk)
{
    /// <summary>Sort key of the Pool page: high win first, then low risk first; a missing rating sorts last.</summary>
    public static int Rank(ChangeRatings? ratings) =>
        ((ratings?.Win?.Level switch { ChangeRating.High => 0, ChangeRating.Medium => 1, ChangeRating.Low => 2, _ => 3 }) * 4)
        + (ratings?.ShippingRisk?.Level switch { ChangeRating.Low => 0, ChangeRating.Medium => 1, ChangeRating.High => 2, _ => 3 });
}

/// <summary>The implementer's self-review. <paramref name="AcceptanceTestResults"/> is its status per acceptance test (null: none given).</summary>
public sealed record SelfReview(string Summary, IReadOnlyList<string> TestsThatProveIt, IReadOnlyList<string> Doubts, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<AtResult>? AcceptanceTestResults = null)
{
    /// <summary>
    /// The findings or failing checks the implementer was given in a fix round and says it did not fix, each with why
    /// (ADR 0052). Null or empty: it fixed what it was given, or this was no fix round.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? NotFixed { get; init; }

    /// <summary>The proof of the change the implementer gave (see <see cref="ProofReport"/>); null when it gave none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ProofReport? Proof { get; init; }

    /// <summary>True when the implementer itself says a finding it was given is still open.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool SaysNotFixed => NotFixed is { Count: > 0 };
}

/// <summary>
/// One proof of the change: a screenshot pair (<paramref name="BeforeImage"/>, <paramref name="AfterImage"/>: files on this computer) for a
/// change of a page, or a measured pair (<paramref name="Before"/>, <paramref name="After"/>: plain text) for a change nobody sees in a page.
/// </summary>
public sealed record ProofItem(string Label, string? BeforeImage = null, string? AfterImage = null, string? Before = null, string? After = null);

/// <summary>The proof the implementer gave. <paramref name="Unavailable"/> says why a proof could not be made (no browser); it never blocks the task.</summary>
public sealed record ProofReport(IReadOnlyList<ProofItem> Items, string? Unavailable = null);

/// <summary>Result of one acceptance test (AT): covered by a passing test, covered by a failing test, to be checked by a person, or not addressed.</summary>
public enum AtStatus
{
    Passed,
    Failed,
    Manual,
    NotCovered,
}

/// <summary>
/// The result of one acceptance test. <paramref name="Detail"/> is the test name for passed and failed, and the reason
/// for manual; it may be empty for not-covered.
/// </summary>
public sealed record AtResult(string AcceptanceTest, AtStatus Status, string? Detail = null)
{
    /// <summary>The status as plain text: passed, failed, manual or not-covered.</summary>
    public static string StatusText(AtStatus status) => status switch
    {
        AtStatus.Passed => "passed",
        AtStatus.Failed => "failed",
        AtStatus.Manual => "manual",
        _ => "not-covered",
    };
}

/// <summary>One finding of the second opinion: the line it cites, the failing scenario or the rule id, and the fix.</summary>
public sealed record SecondOpinionFinding(string File, int Line, string Text, string? Scenario = null, string? RuleId = null, string? Fix = null);

/// <summary>
/// The advisory second opinion of a different model (see <see cref="Config.SecondOpinionConfig"/>). It is shown with the draft
/// and never read by the gate or the verdict.
/// </summary>
public sealed record SecondOpinion(string Model, IReadOnlyList<SecondOpinionFinding> Findings, string? MeaningfulWin = null, string? MergeRisk = null, string? Complexity = null);

/// <summary>
/// A required second opinion that did not run or gave no readable answer (ADR 0247). It is shown on the pull request and the task
/// page, and it holds auto-merge. <see cref="UsageLimit"/> marks a stop by the usage limit, which is retried once after the reset.
/// </summary>
public sealed record SecondOpinionNotRun(string Model, string Reason, bool UsageLimit = false, DateTimeOffset? RetryAt = null)
{
    /// <summary>The words shown on the pull request and the task page.</summary>
    public const string Label = "Second opinion: not run";

    /// <summary>The line shown for this record.</summary>
    public string Line => $"{Label}: {Reason}";
}

public sealed record Evidence(
    string WorkItemId,
    TriageResult? Triage,
    SelfReview? SelfReview,
    ReviewResult? Review,
    /// <summary>One result per acceptance test. Null or empty for a task without acceptance tests.</summary>
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<AtResult>? AcceptanceTestResults = null,
    /// <summary>The advisory second opinion. Null when none ran. Never read by the gate.</summary>
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    SecondOpinion? SecondOpinion = null)
{
    /// <summary>
    /// Set for a delta attempt (ADR 0056): <see cref="Review"/> then read only the part since a head that had passed the
    /// gate, and this names that head and the rounds approved before. Null for a run whose review read the whole change.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Pipeline.DeltaEvidence? Delta { get; init; }

    /// <summary>Set when the second opinion was required for this task and did not run (ADR 0247). Null otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SecondOpinionNotRun? SecondOpinionNotRun { get; init; }

    /// <summary>The labels of the task. Only the gate's <c>consolidation</c> rule reads them (ADR 0088). Null when unknown.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Labels { get; init; }

    /// <summary>
    /// The test files the red-test step created that are unchanged at the judged head (ADR 0317), as git spells them.
    /// Only <c>scope.task-paths</c> reads them. Set by the pipeline from its own record, never by an agent. Null when none.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? UnchangedRedTests { get; init; }

    /// <summary>
    /// Set when the draft pull request's target is not the branch of the task's own release
    /// (<see cref="Config.ReleaseCatalog.TargetWarning"/>). A warning only: the gate never judges it. Null otherwise.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetWarning { get; init; }

    /// <summary>True when the task is a UI task and the implementer was asked for proof; the Proof section then appears even when none came. Null or false otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ProofRequested { get; init; }

    /// <summary>One message per <c>commands.regenerate</c> command that failed before the gate. The gate rejects while there is one. Null or empty otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? RegenerateFailures { get; init; }
}

// ---------- Diagnostics ----------

public sealed record DiagnosticEvent(
    DateTimeOffset Timestamp,
    string Level,
    string Message,
    string? Exception,
    string? Route,
    int? StatusCode,
    double? DurationMs);

public interface IDiagnosticsSource
{
    IAsyncEnumerable<DiagnosticEvent> ReadAsync(CancellationToken ct);
}
