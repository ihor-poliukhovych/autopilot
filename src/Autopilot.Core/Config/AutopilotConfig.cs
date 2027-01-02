namespace Autopilot.Core.Config;

/// <summary>
/// Project settings, read from <c>.autopilot/autopilot.json</c> in the project root.
/// Every property has a default so that an almost empty file is valid.
/// </summary>
public sealed record AutopilotConfig
{
    public const string FolderName = ".autopilot";
    public const string FileName = "autopilot.json";

    [PlannedSetting("The file format version. Nothing branches on it yet.")]
    public int Version { get; init; } = 1;

    /// <summary>Branch that agent branches start from and that draft PRs target.</summary>
    public string BaseBranch { get; init; } = "main";

    private readonly string? _remote;

    /// <summary>
    /// The top-level <c>remote</c> of the file: only what a person set. Null is not written (ADR 0145), so a save never
    /// makes up a remote. <see cref="Remote"/> is the one to use.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("remote")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RemoteSetting { get => _remote; init => _remote = value; }

    /// <summary>The remote the base branch tracks (<c>branch.&lt;base&gt;.remote</c>), read from the repository by the loader. Never written.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? TrackedRemote { get; init; }

    /// <summary>
    /// The git remote that the base branch is compared with and published to. In order: the file's <c>remote</c>, the
    /// <c>remote</c> of the work item or publisher module, the remote the base branch tracks, then "origin" (ADR 0145).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Remote
    {
        get => Clean(_remote) ?? Clean(ModuleRemote(Modules.WorkItems)) ?? Clean(ModuleRemote(Modules.Publisher)) ?? Clean(TrackedRemote) ?? "origin";
        init => _remote = value;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? ModuleRemote(ModuleConfig? module) =>
        module?.Settings is { } settings && settings.TryGetValue("remote", out var remote) ? remote : null;

    /// <summary>
    /// Fetch <c>&lt;remote&gt;/&lt;baseBranch&gt;</c> (<c>git fetch &lt;remote&gt; &lt;base&gt;</c>) before triage, implement and a pool
    /// run, so the base is not stale. A failed fetch is a warning in the run log. Default true; false never fetches.
    /// </summary>
    public bool FetchBeforeRun { get; init; } = true;

    /// <summary>Prefix for agent branches, followed by the work item id.</summary>
    public string BranchPrefix { get; init; } = "autopilot/";

    /// <summary>
    /// How the agent's commits and draft pull request titles are worded: "conventional" (a Conventional
    /// Commits subject, accepted by the usual commit-msg hooks), "id-conventional" (the same with the task id
    /// first, <c>#784 fix(gate): subject</c>) or "plain" (<c>&lt;id&gt;: &lt;title&gt;</c>).
    /// </summary>
    public string CommitStyle { get; init; } = CommitStyles.Conventional;

    /// <summary>
    /// When true, the commits the pool makes lose agent trailers: Co-Authored-By lines and "Generated with" lines.
    /// Default false: messages stay as they are. Commits already made are never rewritten.
    /// </summary>
    public bool StripAgentTrailers { get; init; }

    /// <summary>
    /// Optional branch name template with {id}, {slug}, {subject}, {type}, {title}; must contain {id}.
    /// Unset: <see cref="BranchPrefix"/> followed by the id.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchTemplate { get; init; }

    /// <summary>Optional commit message template (same placeholders). Unset: <see cref="CommitStyle"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CommitTemplate { get; init; }

    /// <summary>Optional pull request title template (same placeholders). Unset: "[autopilot] {title}".</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PrTitleTemplate { get; init; }

    /// <summary>
    /// Optional template that maps a task's iteration or fix version to a release branch, for example
    /// <c>release/release-{major}.{minor}.*</c>. Needs a wildcard (*) or a placeholder ({major}, {minor}, {patch}).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    [PlannedSetting("Only checked when the file is read; no run picks a target branch from it yet.")]
    public string? TargetBranchTemplate { get; init; }

    /// <summary>The tracker field the target branch is read from, for example "iteration". Unset: not used.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    [PlannedSetting("Only checked when the file is read; no run reads the tracker field yet.")]
    public string? TargetBranchField { get; init; }

    /// <summary>The releases the project defines by hand (name, target branch, iteration, dates, state). Empty: no releases.</summary>
    public ReleasesConfig Releases { get; init; } = new();

    /// <summary>Project-wide model for every role (a known model id). Unset: the built-in default of the role.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; init; }

    /// <summary>Project-wide effort: low, medium or high. Unset: the built-in default of the role.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Effort { get; init; }

    /// <summary>
    /// The runner of every role that sets none: subscription (default, the Claude sign-in), api (the key in the environment variable
    /// <c>apiKeyVariable</c>), bedrock or vertex (their usual environment settings). A role's own <c>runner</c> wins.
    /// </summary>
    public string Runner { get; init; } = RunnerKinds.Subscription;

    /// <summary>
    /// Name of the environment variable that holds the API key of an api runner. Unset: ANTHROPIC_API_KEY. Only the name is
    /// stored, never the key; the key goes to the claude process of an api run and nowhere else.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ApiKeyVariable { get; init; }

    /// <summary>The pipeline strategy this project uses (a built-in id such as "simple" or "full"). The runner runs its steps (see <see cref="Autopilot.Core.Pipeline.PipelineRegistry"/>).</summary>
    public string Pipeline { get; init; } = Autopilot.Core.Pipeline.PipelineRegistry.DefaultId;

    public CommandsConfig Commands { get; init; } = new();

    /// <summary>Glob patterns (relative to the project root) the implementer may write to.</summary>
    public IReadOnlyList<string> WritablePaths { get; init; } = ["src/**", "tests/**"];

    /// <summary>
    /// Glob patterns that make a change high risk; such a change always goes to a person. The agent can
    /// never write these files either: the hook treats them like protected paths.
    /// </summary>
    public IReadOnlyList<string> RiskPaths { get; init; } =
    [
        // Authentication code. "Auth" inside "Author" (AuthorSearch.cs) is not authentication; Authority and Authorization are.
        "**/*Auth*/**", "!**/*Author*/**", "**/*Authorit*/**", "**/*Authoriz*/**", "**/*Authoris*/**",
        "**/*Auth*.cs", "!**/*Author*.cs", "**/*Authorit*.cs", "**/*Authoriz*.cs", "**/*Authoris*.cs",
        "**/*Security*/**", "**/*Security*.cs",
        "**/appsettings*.json", "**/*.csproj", "**/Directory.Build.*", "**/Directory.Packages.props",
        "**/*.props", "**/*.targets",
        // Files that dotnet, NuGet, MSBuild or the test runners read by themselves: package sources, the SDK version,
        // response files (more build arguments), test settings and local tools.
        "**/nuget.config", "**/global.json", "**/*.rsp", "**/*.runsettings", "**/xunit.runner.json", "**/testconfig.json",
        "**/.config/dotnet-tools.json",
    ];

    /// <summary>
    /// Extra environment variable names passed to Claude Code and to build and test commands, on top of
    /// the built-in allow-list. Names starting with ANTHROPIC_ or AUTOPILOT_ are never passed.
    /// </summary>
    public IReadOnlyList<string> PassEnvironment { get; init; } = [];

    /// <summary>
    /// Secret files in the worktree (<c>.env</c>, <c>.env.*</c>, <c>appsettings.*.json</c> but not <c>appsettings.json</c>) that the agent
    /// is denied to read, unless a glob here (relative to the project root) names them (ADR 0187). Empty: none may be read.
    /// </summary>
    public IReadOnlyList<string> SecretFilesReadable { get; init; } = [];

    /// <summary>
    /// Host names whose <c>http://</c> or <c>https://</c> URLs an allowed shell command may take as an argument (ADR 0220).
    /// A host matches exactly, ignoring case. Empty: no URL argument is allowed.
    /// </summary>
    public IReadOnlyList<string> AllowedUrlHosts { get; init; } = [];

    /// <summary>
    /// Project rules and context for the agents: project-relative files or folders (for example
    /// <c>docs/agent-rules.md</c> or <c>docs/decisions/</c>). Their text is read from the base commit and
    /// added to the triage, implementer and reviewer prompts. The agent can never write these paths.
    /// </summary>
    public IReadOnlyList<string> Context { get; init; } = [];

    /// <summary>
    /// Which of the repository's own agent assets a run may see: "none" (default), "rules" or "rules+skills".
    /// MCP config and settings files are never applied, whatever the value. See docs/REPO-ASSETS.md.
    /// </summary>
    public string RepoAssets { get; init; } = Config.RepoAssets.None;

    /// <summary>
    /// Whether the agent prompts also get the workspace home folder (<c>~/.autopilot/home/</c>, ADR 0129) after the
    /// project's own knowledge. Set <c>"home": false</c> to opt a project out.
    /// </summary>
    public bool Home { get; init; } = true;

    /// <summary>
    /// Repository agent files chosen one by one: repository-relative paths (forward slashes) of files the detector finds as
    /// rules or skills, for example <c>.claude/rules/code-style.md</c>. Nothing is selected by default. A listed file is given to
    /// the agent whatever <see cref="RepoAssets"/> says; MCP config and settings files are never given. See docs/REPO-ASSETS.md.
    /// </summary>
    public IReadOnlyList<string> RepoAssetFiles { get; init; } = [];

    /// <summary>Who merges. Only "human" exists: the agent never merges.</summary>
    [PlannedSetting("Only \"human\" exists and nothing branches on it: the agent never merges.")]
    public MergeConfig Merge { get; init; } = new();

    /// <summary>Whether triaged items may join the pool by themselves, and up to which risk.</summary>
    public AutoQueueConfig AutoQueue { get; init; } = new();

    /// <summary>How much of the gate's verdict to trust: "ask", "safe" or "high" (read and checked now; behaviour comes later).</summary>
    [PlannedSetting("Read and checked, but no behaviour uses the trust level yet.")]
    public string Trust { get; init; } = TrustLevels.Ask;

    /// <summary>Name and email the agent's commits carry. Null means "Autopilot" with a local address.</summary>
    public IdentityConfig? Identity { get; init; }

    /// <summary>Unattended mode, the pool master, budget, concurrency and the integration branch.</summary>
    public PoolConfig Pool { get; init; } = new();

    /// <summary>Triage settings: the automatic re-triage after the triage rules change.</summary>
    public TriageConfig Triage { get; init; } = new();

    /// <summary>Outgoing notifications. Off until <c>notifications.webhook.url</c> is set.</summary>
    public NotificationsConfig Notifications { get; init; } = new();

    /// <summary>Local tasks: whether a new task is put in the group of its title scope.</summary>
    public TasksConfig Tasks { get; init; } = new();

    /// <summary>Tasks that come from outside: GitHub issues (off by default).</summary>
    public IntakeConfig Intake { get; init; } = new();

    /// <summary>Fix rounds on the integration pull request from allow-listed review comments and red checks (ADR 0200). Off by default.</summary>
    public PullRequestsConfig PullRequests { get; init; } = new();

    /// <summary>Tells another system about task changes with a command. Off until <c>sync.onChange.command</c> is set.</summary>
    public SyncConfig Sync { get; init; } = new();

    /// <summary>
    /// Other projects of the same workspace whose repositories triage and the implementer may read (read-only, at the
    /// base branch). Each entry names the project and says in one line why it matters. Empty: none.
    /// </summary>
    public IReadOnlyList<RelatedProjectConfig> Related { get; init; } = [];

    public GateConfig Gate { get; init; } = new();

    /// <summary>Approval policy by risk tier. Missing: the default tiers.</summary>
    public ApprovalConfig Approval { get; init; } = new();

    /// <summary>How the pull requests Autopilot opens look (ADR for <c>publisher.draft</c>). Not the module choice: that is <c>modules.publisher</c>.</summary>
    public PublisherConfig Publisher { get; init; } = new();

    public RolesConfig Roles { get; init; } = new();

    /// <summary>The Spec step: how a UI task is recognised, and whether the step runs at all.</summary>
    public SpecConfig Spec { get; init; } = new();

    /// <summary>The environments a person verifies after a merge. The Verify step lists only these; none: no Verify step.</summary>
    public VerifyConfig Verify { get; init; } = new();

    /// <summary>Investigate tasks: a question is investigated read-only before anything is decided (ADR 0133).</summary>
    public InvestigateConfig Investigate { get; init; } = new();

    /// <summary>
    /// MCP servers of the project's own <c>.mcp.json</c> (in its workspace folder, the one that wins) or the repository's <c>.mcp.json</c>
    /// that its agents may use, with the exact tools each step may call (ADR 0174, 0280).
    /// Unset: no project MCP server in any run, as before.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<McpServerAccess>? Mcp { get; init; }

    /// <summary>The optional model step that words the review guide of a draft pull request.</summary>
    public ReviewGuideConfig ReviewGuide { get; init; } = new();

    /// <summary>Where the gate's build and test commands run. Default: as the current user.</summary>
    public SandboxConfig Sandbox { get; init; } = new();

    public ModulesConfig Modules { get; init; } = new();

    /// <summary>The optional second-opinion reviewer: off by default.</summary>
    public SecondOpinionConfig SecondOpinion { get; init; } = new();

    /// <summary>Where the project keeps its architecture decision records (markdown files). Read by the Decisions page.</summary>
    public AdrConfig Adr { get; init; } = new();

    /// <summary>Where the project's knowledge entries are kept: in the repository (default) or in the project's workspace folder.</summary>
    public KbConfig Kb { get; init; } = new();
}

/// <summary>The knowledge base settings of a project (<c>kb</c>). See ADR 0118.</summary>
public sealed record KbConfig
{
    /// <summary><see cref="KbStorage.Repository"/> (default) or <see cref="KbStorage.Workspace"/>.</summary>
    public string Storage { get; init; } = KbStorage.Repository;

    /// <summary>
    /// A folder of the person's own Markdown notes (a full local path): agents may not write it, the Knowledge page shows it (ADR 0274).
    /// Null, empty or white space: not set. Only a person sets it, in Settings.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Folder { get; init; }
}

/// <summary>The architecture decision records of the project: one markdown file per decision in <see cref="Path"/>.</summary>
public sealed record AdrConfig
{
    public const string DefaultPath = "docs/adr";

    /// <summary>Folder of the ADR files, relative to the project root. Never outside the project.</summary>
    public string Path { get; init; } = DefaultPath;
}

/// <summary>
/// The second-opinion reviewer: a read-only agent on a different model that reads the finished change after the review and
/// lists findings with cited lines. It is advice for the person only: it never changes the verdict, never edits a file and
/// never blocks the gate. It runs only when the task's triage risk is at least <see cref="MinRisk"/>, so it is off for most tasks.
/// </summary>
public sealed record SecondOpinionConfig
{
    /// <summary>Off by default. When true, <see cref="Model"/> must be set.</summary>
    public bool Enabled { get; init; }

    /// <summary>The lowest triage risk that gets a second opinion. High by default, so only the riskiest tasks pay for it.</summary>
    public RiskLevel MinRisk { get; init; } = RiskLevel.High;

    /// <summary>The model of the second opinion. It must differ from the reviewer's model: a second opinion on the same model shares its blind spots.</summary>
    public string? Model { get; init; }

    /// <summary>The most findings kept; the rest are dropped.</summary>
    public const int MaxFindings = 5;
}

public sealed record MergeConfig
{
    public const string Human = "human";

    [PlannedSetting("Only \"human\" exists and it is only checked when the file is read.")]
    public string By { get; init; } = Human;
}

public sealed record AutoQueueConfig
{
    public bool Enabled { get; init; }

    /// <summary>The highest triage risk that may join the pool by itself.</summary>
    public RiskLevel MaxRisk { get; init; } = RiskLevel.Low;
}

public sealed record IdentityConfig
{
    public string Name { get; init; } = "Autopilot";

    public string Email { get; init; } = "autopilot@localhost";
}

public static class CommitStyles
{
    public const string Conventional = "conventional";
    public const string Plain = "plain";

    /// <summary>The task id first, then a Conventional Commits header: <c>#784 fix(gate): subject</c>, with no <c>Refs:</c> footer.</summary>
    public const string IdConventional = "id-conventional";

    public static IReadOnlyList<string> All { get; } = [Conventional, Plain, IdConventional];
}

public static class TrustLevels
{
    public const string Ask = "ask";
    public const string Safe = "safe";
    public const string High = "high";

    public static IReadOnlyList<string> All { get; } = [Ask, Safe, High];
}

public sealed record CommandsConfig
{
    /// <summary>Optional. Prepares a clean checkout (install dependencies); runs before build and test.</summary>
    public string? Setup { get; init; }

    /// <summary>
    /// Commands that regenerate files generated from the code (a settings reference, an API schema). The pipeline runs them in
    /// the worktree after the implementer's last change and before the gate, and again after the base branch is merged in;
    /// changed files are committed as "chore(docs): regenerate reference files". A command that fails is a gate finding.
    /// A leading NAME=value sets an environment variable of the command. Default: none.
    /// </summary>
    public IReadOnlyList<string> Regenerate { get; init; } = [];

    public string Build { get; init; } = "dotnet build";
    public string Test { get; init; } = "dotnet test";

    /// <summary>
    /// True: agents may not run the whole test suite, only the tests of their change; the merge gate runs everything
    /// (ADR 0068). For a project whose suite takes longer than the time limit of one shell command. Off by default.
    /// </summary>
    public bool FullTestsInGateOnly { get; init; }
}

public sealed record GateConfig
{
    /// <summary>
    /// Files changed outside tests; test files do not count. The project value: <see cref="ConfiguredMaxFilesChanged"/>,
    /// else the value of <see cref="Preset"/>, else the built-in default (see GateLimitResolver).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int MaxFilesChanged
    {
        get => Autopilot.Core.Gate.GateLimitResolver.ProjectValue(this, Autopilot.Core.Gate.GateLimit.Files);
        init => ConfiguredMaxFilesChanged = value;
    }

    /// <summary>Added plus removed lines in files that are not tests. Resolved like <see cref="MaxFilesChanged"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int MaxSourceLinesChanged
    {
        get => Autopilot.Core.Gate.GateLimitResolver.ProjectValue(this, Autopilot.Core.Gate.GateLimit.SourceLines);
        init => ConfiguredMaxSourceLinesChanged = value;
    }

    /// <summary>gate.maxFilesChanged as the project set it. Null: not set, the preset or the default applies.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("maxFilesChanged")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? ConfiguredMaxFilesChanged { get; init; }

    /// <summary>gate.maxSourceLinesChanged as the project set it. Null: not set.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("maxSourceLinesChanged")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? ConfiguredMaxSourceLinesChanged { get; init; }

    /// <summary>Name of a preset in <see cref="Presets"/>. Null: none, the built-in defaults apply.</summary>
    public string? Preset { get; init; }

    /// <summary>Named sets of the two limits. A file may add presets or change these.</summary>
    public IReadOnlyDictionary<string, GatePreset> Presets { get; init; } = GatePreset.Builtin();

    /// <summary>
    /// The most a slice plan multiplies the two size limits by: a task with N slices may change N times the
    /// files and lines of one task, but never more than this many times.
    /// </summary>
    public int MaxSliceMultiplier { get; init; } = 4;

    /// <summary>Added lines in test files above which the gate warns (never rejects). 0 or less turns the warning off.</summary>
    public int MaxTestLinesAdded { get; init; } = 400;

    /// <summary>Glob patterns that mark a file as a test file.</summary>
    public IReadOnlyList<string> TestPaths { get; init; } = ["tests/**", "**/*Tests/**", "**/*Tests.cs", "**/*Test.cs"];

    /// <summary>
    /// Glob patterns that mark a file as documentation. A change that touches only tests and documentation does not
    /// need a new test line (<see cref="RequireTestChange"/>), and the size limits do not count it (ADR 0136); path rules still see these files.
    /// </summary>
    public IReadOnlyList<string> DocPaths { get; init; } = ["docs/**", "**/*.md", "*.md"];

    /// <summary>
    /// Glob patterns that mark a file as generated (EF Core migration designers and model snapshots by default). The size limits
    /// do not count these files; path rules such as riskPaths still see them (ADR 0228). A project value replaces the default.
    /// </summary>
    public IReadOnlyList<string> GeneratedPaths { get; init; } = ["**/Migrations/*.Designer.cs", "**/Migrations/*ModelSnapshot.cs"];

    /// <summary>When non-test code changed, at least one test file must change too.</summary>
    public bool RequireTestChange { get; init; } = true;

    /// <summary>
    /// "full" runs every test for a task; "affected" builds once and runs only the test projects that
    /// reference a changed project. "ci" (ADR 0236) builds once and runs only the test classes that cover the change; the pool
    /// merges a task only when its pull request's CI is green. The pool's final PR check and the post-merge check are always full.
    /// </summary>
    public string Scope { get; init; } = GateScopes.Full;

    /// <summary>
    /// Off by default; on, <c>gate-base</c> saves time by building only the plan's test projects, not the solution: only for test projects that reference all they need, else a removed test can pass (ADR 0296).
    /// It can miss tests that are not compiled or have fewer cases when a project is built alone: a theory that reads the output of a
    /// project it does not reference, or sources taken in by a <c>$(SolutionDir)</c> path.
    /// </summary>
    public bool BaseBuildsOnlyTestProjects { get; init; }

    /// <summary>
    /// Test projects that run in every affected plan, whatever the change touches (for example the convention tests that check the
    /// whole source tree). Empty by default: plans stay as the selection made them.
    /// </summary>
    public IReadOnlyList<AlwaysRunTest> AlwaysRunTests { get; init; } = [];

    /// <summary>Where the gate reads test counts from. Default: detect the format from the files found.</summary>
    public TestReportConfig TestReport { get; init; } = new();

    /// <summary>
    /// How many full test runs, the test steps of gates and the ones agents start, may run at once on this machine, counted over the
    /// pools of one workspace (ADR 0262, ADR 0343). The test projects of a run go in parallel inside its slot; the other runs wait.
    /// At least 1.
    /// </summary>
    public int MaxConcurrentTestSteps { get; init; } = 1;

    /// <summary>The default of <see cref="CommandTimeoutMinutes"/>.</summary>
    public const int DefaultCommandTimeoutMinutes = 30;

    /// <summary>
    /// How long one gate command (setup, build, or one test run) may take on a clean checkout. A command that runs out of it
    /// is an infrastructure stop, not a task failure. Null means <see cref="DefaultCommandTimeoutMinutes"/>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? CommandTimeoutMinutes { get; init; }

    /// <summary>The timeout of one gate command: the project's <see cref="CommandTimeoutMinutes"/> or the default.</summary>
    public TimeSpan CommandTimeout() => TimeSpan.FromMinutes(CommandTimeoutMinutes ?? DefaultCommandTimeoutMinutes);
}

/// <summary>One named set of the two gate size limits.</summary>
public sealed record GatePreset
{
    /// <summary>The preset a new project gets from the setup wizard.</summary>
    public const string DefaultName = "normal";

    public int MaxFilesChanged { get; init; } = 6;
    public int MaxSourceLinesChanged { get; init; } = 150;

    /// <summary>small, normal (equal to the built-in defaults) and large.</summary>
    public static IReadOnlyDictionary<string, GatePreset> Builtin() => new Dictionary<string, GatePreset>(StringComparer.OrdinalIgnoreCase)
    {
        ["small"] = new() { MaxFilesChanged = 3, MaxSourceLinesChanged = 80 },
        ["normal"] = new(),
        ["large"] = new() { MaxFilesChanged = 15, MaxSourceLinesChanged = 600 },
    };

    public static GatePreset? Find(GateConfig? gate, string? name)
    {
        if (gate?.Presets is null || string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        foreach (var (key, value) in gate.Presets)
        {
            if (string.Equals(key, name.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
    }
}

/// <summary>One <c>gate.alwaysRunTests</c> entry: a test project path and an optional <c>dotnet test --filter</c> expression.</summary>
public sealed record AlwaysRunTest
{
    /// <summary>The test project (<c>*.csproj</c>) path relative to the checkout root.</summary>
    public string Project { get; init; } = string.Empty;

    /// <summary>A <c>dotnet test --filter</c> expression; empty runs the whole project.</summary>
    public string? Filter { get; init; }
}

public sealed record TestReportConfig
{
    /// <summary>One of <see cref="TestReportKinds.All"/>.</summary>
    public string Kind { get; init; } = TestReportKinds.Auto;

    /// <summary>
    /// Glob pattern, relative to the checkout, of the report files the test command writes
    /// (for example <c>reports/junit.xml</c>). Empty means the usual locations for the kind.
    /// </summary>
    public string Path { get; init; } = string.Empty;
}

public static class TestReportKinds
{
    public const string Auto = "auto";
    public const string Trx = "trx";
    public const string Junit = "junit";
    public const string JestJson = "jest-json";

    public const string VitestJson = "vitest-json";

    public static IReadOnlyList<string> All { get; } = [Auto, Trx, Junit, JestJson, VitestJson];
}

public static class GateScopes
{
    public const string Full = "full";
    public const string Affected = "affected";

    /// <summary>Opt-in (ADR 0236): the gate builds and runs only the tests that cover the change; the full suite is the pull request's CI.</summary>
    public const string Ci = "ci";

    public static IReadOnlyList<string> All { get; } = [Full, Affected, Ci];
}

public sealed record RolesConfig
{
    public RoleConfig Triage { get; init; } = RoleConfig.TriageDefault;
    public RoleConfig Implementer { get; init; } = RoleConfig.ImplementerDefault;
    public RoleConfig Reviewer { get; init; } = RoleConfig.ReviewerDefault;

    /// <summary>The test-first step's agent: writes failing tests only, in the test paths.</summary>
    public RoleConfig RedTest { get; init; } = RoleConfig.RedTestDefault;

    /// <summary>The research agent: reads the web and the repository, returns a report as its answer, writes nothing.</summary>
    public RoleConfig Research { get; init; } = RoleConfig.ResearchDefault;

    /// <summary>The Spec step's agent: writes the mockup file of a task and nothing else.</summary>
    public RoleConfig Spec { get; init; } = RoleConfig.SpecDefault;

    /// <summary>The review-guide wording agent: gets facts in the prompt, needs no tool, returns prose only.</summary>
    public RoleConfig ReviewGuide { get; init; } = RoleConfig.ReviewGuideDefault;

    /// <summary>The investigation agent: reads the code and the git history, no write tool; MCP tools only as <c>investigate.mcp</c> allows.</summary>
    public RoleConfig Investigate { get; init; } = RoleConfig.InvestigateDefault;

    public RoleConfig For(AgentRole role) => role switch
    {
        AgentRole.Triage => Triage,
        AgentRole.Implementer => Implementer,
        AgentRole.Reviewer => Reviewer,
        AgentRole.RedTest => RedTest,
        AgentRole.Research => Research,
        AgentRole.Spec => Spec,
        AgentRole.ReviewGuide => ReviewGuide,
        AgentRole.Investigate => Investigate,
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, null),
    };
}

public sealed record RoleConfig
{
    /// <summary>Claude Code model name or alias. Null means Claude Code's default.</summary>
    public string? Model { get; init; }

    /// <summary>The runner of this role: subscription, api, bedrock or vertex. Null: the project's <c>runner</c>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Runner { get; init; }

    /// <summary>
    /// The hard ceiling of tool calls in one run; the hook denies every call after it and says so. It is high on purpose:
    /// it only stops a run that never ends, while <see cref="StallCalls"/> stops one that makes no progress. An older
    /// config's <c>maxToolCalls</c> is read as this ceiling.
    /// </summary>
    public int MaxToolCalls { get; init; } = DefaultMaxToolCalls;

    /// <summary>
    /// The stall check: a run that can change files stops when it makes this many tool calls in a row with no new file
    /// change and no new build or test run. A role that only reads (triage, reviewer, research) has no stall check, because
    /// reading is its work; for it only <see cref="MaxToolCalls"/> applies.
    /// </summary>
    public int StallCalls { get; init; } = DefaultStallCalls;

    /// <summary>
    /// Minutes one run of the role may take before it is stopped. Null: the default of the role
    /// (<see cref="DefaultTimeoutMinutes"/>: 60 for the implementer, 30 for the others).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? TimeoutMinutes { get; init; }

    public const int DefaultMaxToolCalls = 300;
    public const int DefaultStallCalls = 40;

    /// <summary>The run timeout of a role when the project sets none: 60 minutes for the implementer, 30 for the others.</summary>
    public static int DefaultTimeoutMinutes(AgentRole role) => role == AgentRole.Implementer ? 60 : 30;

    /// <summary>The timeout of a run of the given role: the project's <see cref="TimeoutMinutes"/> or the role's default.</summary>
    public TimeSpan TimeoutFor(AgentRole role) => TimeSpan.FromMinutes(TimeoutMinutes ?? DefaultTimeoutMinutes(role));

    /// <summary>True when the role may change files, so the stall check applies to it.</summary>
    public bool CanChangeFiles => (AllowedTools ?? []).Any(t => t is "Edit" or "Write" or "MultiEdit" or "NotebookEdit");

    /// <summary>Claude Code tool names the role may use, for example Read, Grep, Glob, Edit, Write, Bash.</summary>
    public IReadOnlyList<string> AllowedTools { get; init; } = [];

    /// <summary>
    /// Shell commands the role may run through the Bash tool. A command is allowed when it
    /// equals an entry or starts with an entry followed by a space. Empty means no shell.
    /// </summary>
    public IReadOnlyList<string> AllowedCommands { get; init; } = [];

    public static RoleConfig TriageDefault { get; } = new()
    {
        MaxToolCalls = 40,
        AllowedTools = ["Read", "Grep", "Glob"],
    };

    public static RoleConfig ImplementerDefault { get; } = new()
    {
        AllowedTools = ["Read", "Grep", "Glob", "Edit", "Write", "Bash"],
        AllowedCommands = ["dotnet build", "dotnet test", "git diff", "git status"],
    };

    public static RoleConfig RedTestDefault { get; } = new()
    {
        AllowedTools = ["Read", "Grep", "Glob", "Edit", "Write", "Bash"],
        AllowedCommands = ["dotnet build", "dotnet test", "git diff", "git status"],
    };

    /// <summary>
    /// Web access and read-only repository tools. No Bash, Edit or Write: the report is the agent's answer and
    /// Autopilot stores it, so the role cannot change the repository or anything else on disk.
    /// </summary>
    public static RoleConfig ResearchDefault { get; } = new()
    {
        MaxToolCalls = 40,
        AllowedTools = ["Read", "Grep", "Glob", "WebFetch", "WebSearch"],
    };

    /// <summary>
    /// Read-only repository tools plus Write, which the harness limits to the one mockup file of the task. No Bash and no Edit:
    /// the requirements are the agent's answer and Autopilot stores them in the task.
    /// </summary>
    public static RoleConfig SpecDefault { get; } = new()
    {
        MaxToolCalls = 40,
        AllowedTools = ["Read", "Grep", "Glob", "Write"],
    };

    /// <summary>
    /// Read-only repository tools and the shell for read-only git commands (the pipeline adds those). No Edit and no Write: the
    /// report is the agent's answer and Autopilot stores it. MCP tools are added only from <c>investigate.mcp</c>.
    /// </summary>
    public static RoleConfig InvestigateDefault { get; } = new()
    {
        MaxToolCalls = 80,
        AllowedTools = ["Read", "Grep", "Glob", "Bash"],
    };

    /// <summary>Read only, and a few calls: the facts are in the prompt, so the agent has nothing to look up.</summary>
    public static RoleConfig ReviewGuideDefault { get; } = new()
    {
        MaxToolCalls = 5,
        AllowedTools = ["Read"],
    };

    public static RoleConfig ReviewerDefault { get; } = new()
    {
        MaxToolCalls = 40,
        AllowedTools = ["Read", "Grep", "Glob", "Bash"],
        AllowedCommands = ["dotnet build", "dotnet test", "git diff", "git log", "git show", "git status"],
    };
}

public enum AgentRole
{
    Triage,
    Implementer,
    Reviewer,
    RedTest,
    Research,
    Spec,
    ReviewGuide,

    /// <summary>The investigation of a task that is a question: reads, calls the allowed read-only tools and writes a report.</summary>
    Investigate,
}

/// <summary>
/// The opt-in sandbox seam of the merge gate. <see cref="RunAs"/> names a Windows account; the gate then starts
/// <c>commands.build</c> and <c>commands.test</c> as that account, with its password read from Windows Credential
/// Manager under <c>autopilot-sandbox/&lt;account&gt;</c>. Absent: the current user, as before.
/// </summary>
public sealed record SandboxConfig
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RunAs { get; init; }
}

/// <summary>The review-guide wording step. Off by default; the guide's files and facts are always chosen by code.</summary>
/// <summary>
/// <c>investigate</c>: the investigation of a task that is a question (ADR 0133). The agent has no write tool. MCP servers of the
/// project's <c>.mcp.json</c> reach it only through <see cref="Mcp"/>: a server name and, for it, the exact tool names it may call.
/// A server that is not listed, or listed with no tool, gives the agent nothing.
/// </summary>
public sealed record InvestigateConfig
{
    public const int DefaultTimeoutMinutes = 30;
    public const int DefaultMaxToolCalls = 80;

    /// <summary>On by default: the agent can only read. False: a question stays needs-human for a person, as before.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Server name (a key of the project's <c>.mcp.json</c>) to the tool names the investigation may call. Empty: no MCP tool.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Mcp { get; init; } = new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>Minutes one investigation may take before it is stopped.</summary>
    public int TimeoutMinutes { get; init; } = DefaultTimeoutMinutes;

    /// <summary>The most tool calls of one investigation; the budget in steps.</summary>
    public int MaxToolCalls { get; init; } = DefaultMaxToolCalls;

    /// <summary>The most money one investigation may cost, in US dollars. Null: no cap.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? MaxCostUsd { get; init; }
}

/// <summary>
/// One entry of the <c>mcp</c> setting: a server name from the project's <c>.mcp.json</c> and, per step, the exact tool names that
/// step may call. A step that is not listed gets nothing from the server. No wildcard, and never a whole server.
/// </summary>
public sealed record McpServerAccess
{
    /// <summary>The steps an entry may name.</summary>
    public static readonly IReadOnlyList<string> Steps = ["triage", "investigate", "build", "review", "schedule"];

    /// <summary>The name of a server of the project's <c>.mcp.json</c>.</summary>
    public string Server { get; init; } = string.Empty;

    /// <summary>Step (<see cref="Steps"/>) to the tool names that step may call.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Tools { get; init; } = new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>The image file types an <see cref="Icon"/> may have (ADR 0283).</summary>
    public static readonly IReadOnlyList<string> IconExtensions = [".png", ".jpg", ".jpeg", ".gif", ".webp", ".svg"];

    /// <summary>A name for the server on the pipeline page (ADR 0283). Without one the server name is shown.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; init; }

    /// <summary>An image file (png, jpg, jpeg, gif, webp, svg) as a path relative to the project's config folder, shown beside a step that called the server (ADR 0283). An absolute path, a path out of the folder and other file types are refused. Without one the first letter of the title is shown.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Icon { get; init; }
}

public sealed record ReviewGuideConfig
{
    public bool Enabled { get; init; }
}

/// <summary>
/// The Spec step. The built-in <see cref="UiPaths"/> is empty (stack-neutral): setup writes the UI files of the detected stack. A task is a UI task when its paths touch <see cref="UiPaths"/> or its title or labels hold one of
/// <see cref="UiWords"/> (whole words). Only this setting decides it, never the text of a task. A project with no UI turns the step off.
/// </summary>
public sealed record SpecConfig
{
    public bool Enabled { get; init; } = true;

    public IReadOnlyList<string> UiPaths { get; init; } = [];

    public IReadOnlyList<string> UiWords { get; init; } = ["ui", "design", "page", "banner", "dialog", "wizard", "form", "screen"];
}

/// <summary>
/// The Verify step of the stepper. Autopilot does not deploy or test an environment itself: a person (or a skill) checks it
/// and sets the label <c>verified:dev</c> or <c>verified:prod</c>. <see cref="Environments"/> says which of the two the project
/// checks. Empty by default: a project that verifies nothing has no Verify step and its Done does not wait for one.
/// </summary>
public sealed record VerifyConfig
{
    public const string Dev = "dev";
    public const string Prod = "prod";

    /// <summary>The environments that are verified: "dev", "prod", or both. Empty: Verify is not shown.</summary>
    public IReadOnlyList<string> Environments { get; init; } = [];

    /// <summary>
    /// ADR 0169: per environment ("dev" or "prod"), the command (arguments as a list) that prints the commit deployed there.
    /// The deployed check of <c>schedule tick</c> runs it. Empty by default: nothing runs.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> DeployedCommitCommand { get; init; } = new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>True when <paramref name="environment"/> ("dev" or "prod") is one of <see cref="Environments"/> (case-insensitive).</summary>
    public bool Checks(string environment) => (Environments ?? []).Any(e => string.Equals(e?.Trim(), environment, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The project's own check per environment ("dev", "prod"), run by <c>schedule tick</c> once a task has <c>deployed:&lt;env&gt;</c>
    /// (ADR 0170). Autopilot only runs it; it never deploys. No entry for an environment: that environment is verified by hand.
    /// </summary>
    public IReadOnlyDictionary<string, VerifyCheckCommand> CheckCommand { get; init; } = new Dictionary<string, VerifyCheckCommand>();

    /// <summary>The check of <paramref name="environment"/> (case-insensitive), or null when it has none.</summary>
    public VerifyCheckCommand? CheckFor(string environment) =>
        (CheckCommand ?? new Dictionary<string, VerifyCheckCommand>())
            .Where(p => string.Equals(p.Key?.Trim(), environment, StringComparison.OrdinalIgnoreCase) && p.Value is { Args.Count: > 0 })
            .Select(p => p.Value).FirstOrDefault();
}

/// <summary>A check command: the executable and its arguments as a list (no shell), and a time limit in seconds.</summary>
public sealed record VerifyCheckCommand
{
    public const int DefaultTimeoutSeconds = 300;

    public IReadOnlyList<string> Args { get; init; } = [];

    public int TimeoutSeconds { get; init; } = DefaultTimeoutSeconds;
}

public sealed record PublisherConfig
{
    /// <summary>
    /// True (default): Autopilot opens draft pull requests. False: normal ones, ready for review. Either way it never votes,
    /// completes or merges a pull request by itself, and it marks one ready and sets GitHub auto-merge only when
    /// <see cref="AutoMerge"/> is on (ADR 0235).
    /// </summary>
    public bool Draft { get; init; } = true;

    /// <summary>
    /// False (default): nothing changes. True (GitHub publisher only, ADR 0235): a passed change that touches no <c>riskPaths</c>, has no
    /// held assertion changes and passes the leak check gets its pull request marked ready and GitHub auto-merge set
    /// (squash, delete branch); GitHub merges it when its checks pass. Any other change stays for a person, with the reason.
    /// </summary>
    public bool AutoMerge { get; init; }

    /// <summary>Regular expressions of the leak check: a match in the diff, the pull request body or a commit message blocks auto-merge.</summary>
    public IReadOnlyList<string> LeakPatterns { get; init; } = [];
}

public sealed record ModulesConfig
{
    public ModuleConfig WorkItems { get; init; } = new() { Type = "local" };
    public ModuleConfig Publisher { get; init; } = new() { Type = "local" };
    public ModuleConfig Diagnostics { get; init; } = new() { Type = "none" };
}

/// <summary>A module choice plus free-form settings that only that module reads.</summary>
public sealed record ModuleConfig
{
    public string Type { get; init; } = "none";

    /// <summary>Each value is a string; a list in the file is kept as its JSON text (<see cref="ModuleSettingsConverter"/>).</summary>
    [System.Text.Json.Serialization.JsonConverter(typeof(ModuleSettingsConverter))]
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();
}

/// <summary>A related project: its key in the workspace and one line on why the work of this project needs it.</summary>
public sealed record RelatedProjectConfig
{
    public string Project { get; init; } = string.Empty;

    public string Why { get; init; } = string.Empty;
}
