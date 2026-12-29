using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Diagnostics;
using Autopilot.Core.Diff;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Investigate;
using Autopilot.Core.Local;
using Autopilot.Core.Prompts;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pipeline;

/// <summary>Everything the pipeline needs. The CLI builds the real set; tests pass fakes.</summary>
public sealed record AutopilotPipelineOptions
{
    /// <summary>Autopilot mode answers questions: triage is told so (ADR 0207). Null means off.</summary>
    public Func<bool>? AutopilotMode { get; init; }

    /// <summary>
    /// ADR 0275. The project's trusted sites. When set, triage finds the links of a task, asks a person about each unknown host and
    /// reads the links of trusted hosts with <see cref="LinkReader"/> before the agent runs. Null: links are not looked at.
    /// </summary>
    public Autopilot.Core.Net.TrustedSiteStore? TrustedSites { get; init; }

    /// <summary>Reads the links of trusted sites; null uses the default reader. Tests set it to a fake.</summary>
    public Autopilot.Core.Net.LinkReader? LinkReader { get; init; }

    /// <summary>Project root; must be the git repository's top-level folder.</summary>
    public required string ProjectRoot { get; init; }

    /// <summary>Folder with the project's tasks and out/. Null means <c>.autopilot/</c> in the project root.</summary>
    public string? DataFolder { get; init; }

    public required AutopilotConfig Config { get; init; }
    public required IWorkItemSource WorkItems { get; init; }
    public required IAgentRunner Runner { get; init; }
    public required IPublisher Publisher { get; init; }

    /// <summary>
    /// Asked before each step of a task and right before it is published (ADR 0261). False: this machine lost the claim on the
    /// task, so the work stops. Null: no task source with claims.
    /// </summary>
    public Func<string, CancellationToken, Task<bool>>? ConfirmClaim { get; init; }
    public required GitClient Git { get; init; }
    public required IGateFactsCollector Facts { get; init; }

    /// <summary>Folder for agent worktrees, outside the project.</summary>
    public required string WorktreeRoot { get; init; }

    /// <summary>
    /// The file that keeps the times of the gate's steps per project (the last 10 runs of each), so a step much slower than usual
    /// is noticed. Null: slow steps are not watched.
    /// </summary>
    public string? GateStepTimesFile { get; init; }

    /// <summary>
    /// Told after each gate run whether its base commit is red (ADR 0162): the fact, or null when the base is green, and the task id.
    /// The pool's workspace keeps one Inbox item per red base commit. Null: nobody is told.
    /// </summary>
    public Action<BaseRedFact?, string>? OnBaseRed { get; init; }

    /// <summary>
    /// Told after a gate run in which tests passed only on a rerun (ADR 0189): the test names and the task id. The workspace counts
    /// them per test, keeps one Inbox item per task and files a fix task at the threshold. Null: nobody is told.
    /// </summary>
    public Action<IReadOnlyList<string>, string>? OnFlaky { get; init; }

    /// <summary>
    /// Where assertion changes of existing tests wait for a person and where their approvals are kept (ADR 0203). Null: a changed
    /// assertion can only be approved in the task text, and a held change is still reported but nothing records the approval.
    /// </summary>
    public Gate.AssertionApprovalStore? AssertionApprovals { get; init; }

    /// <summary>The gate. Defaults to <see cref="MergeGate.Evaluate"/>.</summary>
    public Func<GateInput, AutopilotConfig, GateDecision> EvaluateGate { get; init; } = MergeGate.Evaluate;

    /// <summary>
    /// Runs <c>commands.setup</c> in the worktree: (command, working directory, timeout, token). Null runs the real shell.
    /// Tests replace it so that no process is started.
    /// </summary>
    public Func<string, string, TimeSpan, CancellationToken, Task<Process.ProcessResult>>? RunSetup { get; init; }

    /// <summary>Runs one <c>commands.regenerate</c> command in the worktree. Null runs the real shell. Tests replace it so that no process is started.</summary>
    public RegenerateRunner? RunRegenerate { get; init; }

    /// <summary>Finds the chosen pipeline definition of a project. Tests replace it to run a custom definition.</summary>
    public Func<AutopilotConfig, PipelineDefinition> ResolvePipeline { get; init; } = PipelineRegistry.Resolve;

    /// <summary>Progress lines for a person. Null for silence.</summary>
    public TextWriter? Log { get; init; }

    /// <summary>
    /// The cap on Fixing → ReVerify → review rounds in one run, counted across the review step and the gate fix round.
    /// The default (<see cref="FixRoundCap.Default"/>) is what the shipped pipelines used before the cap existed.
    /// </summary>
    public int MaxFixRounds { get; init; } = FixRoundCap.Default;

    /// <summary>
    /// ADR 0239: a fix round for the reviewer's finding that commits nothing is run once more with the finding first, and a
    /// reason it gives for changing nothing parks the task as a question. Off ends such a run as ADR 0052 says; the CLI switches it on.
    /// </summary>
    public bool RerunUnchangedFix { get; init; }

    /// <summary>
    /// The read-only diagnostics MCP server, or null when diagnostics is off. When set, triage and
    /// implementer runs get it as the <c>diagnostics</c> server plus its four tools; the reviewer never does.
    /// </summary>
    public McpServerSpec? DiagnosticsServer { get; init; }

    /// <summary>
    /// How an implementer calls <c>autopilot adr next</c> for its own project to get an ADR or decision number. Null: it cannot,
    /// and takes the next free number it sees.
    /// </summary>
    public AdrNumberCli? AdrNumbers { get; init; }

    /// <summary>The project's key, given to listed project MCP servers as <c>AUTOPILOT_PROJECT</c> (ADR 0282). Null: the variable is left out.</summary>
    public string? ProjectKey { get; init; }

    /// <summary>The workspace sign-ins taken in turn (ADR 0074). Used to fix the sign-in of a new agent session before it starts, so a resume keeps it. Null: none.</summary>
    public Autopilot.Core.Workspace.ClaudeSignInRotation? SignIns { get; init; }

    /// <summary>
    /// Takes the per-task triage lock (the id of the work item is the argument) and returns the handle that releases it.
    /// Throws <see cref="Pool.TaskLockHeldException"/> when a live process already triages that task. Null means no lock.
    /// </summary>
    public Func<string, IDisposable>? AcquireTriageLock { get; init; }

    /// <summary>
    /// Triage and investigate read the branch of each task's release (<see cref="TaskBaseBranch"/>), for callers whose Build does
    /// the same. Off in a pool run: its base branch is already set to the branch it builds on.
    /// </summary>
    public bool ReadTaskRelease { get; init; }

    /// <summary>
    /// Writes the "## Spec" section (work item id, its content) into the stored task text. Null leaves the task as it is:
    /// the Spec still reaches the implementer of this run. A tracker task is not written.
    /// </summary>
    public Func<string, Spec.SpecContent, CancellationToken, Task>? SaveSpec { get; init; }

    /// <summary>
    /// Writes a line into the history of the task (the work item id, the summary, the detail). The pipeline logs a re-plan of
    /// the slices there. Null logs nothing on the task; the run log has the line either way.
    /// </summary>
    public Func<string, string, string?, CancellationToken, Task>? LogOnTask { get; init; }

    /// <summary>
    /// The questions triage asked on a task, with their answers (<see cref="EarlierAnswers"/>). Triage gets the answered
    /// ones, and a new question that repeats one is not kept: triage is asked once more with the answer. Null for a task
    /// source that keeps no answers.
    /// </summary>
    public Func<string, IReadOnlyList<TaskQuestion>>? EarlierQuestions { get; init; }

    /// <summary>The task store (local tasks, or the copies of tracker items) that resolves the ids of depends-on labels; null: ids are used as written.</summary>
    public Autopilot.Core.Tasks.LocalTaskService? DependencyTasks { get; init; }

    /// <summary>
    /// The comments a person wrote in Autopilot on a tracker item (the tracker does not have them). Triage gets them marked as
    /// local answers, so an answer given with <c>autopilot task comment</c> is not ignored. Null for a task source of local tasks.
    /// </summary>
    public Func<string, IReadOnlyList<string>>? LocalAnswers { get; init; }

    /// <summary>
    /// Whether a person wrote any comment on the task or on the local copy of a tracker item; the hold of a security task reads it
    /// (ADR 0307). Null means not wired: the hold then takes it as "could not be read" and holds a security task.
    /// </summary>
    public Func<string, bool>? PersonCommented { get; init; }

    /// <summary>
    /// The comments a person or the pool master wrote on a local task after its last implementer run (<see cref="Tasks.PersonNotes"/>,
    /// ADR 0268). Read once when a run starts; the implementer and reviewer prompts get them as "A person sent this back". Null:
    /// none (a source whose comments are tracker text, which stays untrusted).
    /// </summary>
    public Func<string, IReadOnlyList<string>>? PersonNotes { get; init; }

    /// <summary>
    /// Prepares the read-only copies of the related projects (<c>related</c> in the config; the argument reports a warning for
    /// the run log). Triage and implementer runs read them and their prompts name them. Null: no related projects.
    /// </summary>
    public Func<Action<string>, CancellationToken, Task<IReadOnlyList<RelatedRepository>>>? PrepareRelated { get; init; }

    /// <summary>
    /// Runs one configured command line (the build, then the tests) in the task's worktree after a slice of a slice
    /// plan; the arguments are the command line and the worktree. Null runs it in the shell.
    /// </summary>
    public Func<string, string, CancellationToken, Task<SliceCommandResult>>? RunSliceCommand { get; init; }

    /// <summary>
    /// Runs the build command once in a fresh worktree before the implementer (ADR 0216). Null runs it in the shell, except
    /// when <see cref="RunSliceCommand"/> replaces the shell: then no pre-implementer build runs, so a test that fakes the
    /// commands of a run does not see an extra one.
    /// </summary>
    public Func<string, string, CancellationToken, Task<SliceCommandResult>>? RunWorktreeBuild { get; init; }

    /// <summary>
    /// Runs the build and the tests for the red check after the red-test step. Null runs the configured commands like
    /// <see cref="RunSliceCommand"/> (the shell by default).
    /// </summary>
    public ITestRunner? TestRunner { get; init; }

    /// <summary>
    /// <c>--model</c> and <c>--effort</c> of the command. They win over the task's labels, the pool and project settings.
    /// Only the implementer runs use them; the other roles keep their own configured model.
    /// </summary>
    public Models.CliModelSelection? ModelSelection { get; init; }

    /// <summary>
    /// The goal checks a person stored on tasks (D-071). A task that has one gets the goal check step after its implementer
    /// run. Null: no task has one.
    /// </summary>
    public Tasks.IGoalCheckSource? GoalChecks { get; init; }

    /// <summary>The clock of the goal check's minutes cap. Null is the system clock; tests give a fake one.</summary>
    public TimeProvider? Clock { get; init; }

    /// <summary>How the pipeline waits for a usage limit to reset before the one retry of the second opinion (ADR 0247). Null waits on <see cref="Clock"/>; tests give their own.</summary>
    public Func<TimeSpan, CancellationToken, Task>? SecondOpinionWait { get; init; }

    /// <summary>
    /// Fetches the base branch (the arguments are the remote, the branch). Null runs <c>git fetch &lt;remote&gt; &lt;branch&gt;</c>
    /// in the project; a test gives its own so that nothing touches a network.
    /// </summary>
    public Func<string, string, CancellationToken, Task<FetchResult>>? FetchBase { get; init; }
}

/// <summary>
/// Triage, implement, review, gate, publish. The agent never commits, merges, or decides the outcome:
/// the harness commits, the gate decides, and a person merges.
/// </summary>
public sealed partial class AutopilotPipeline(AutopilotPipelineOptions options)
{
    private AutopilotConfig _cachedConfig = options.Config;

    /// <summary>The base branch to use now, read before each use; null or empty keeps the configured one. The pool sets it to the stored integration branch (ADR 0291).</summary>
    public Func<string?>? BaseBranchNow { get; set; }

    // ADR 0291: a pool run that switched to a new integration branch gives each task started after it the new branch as its base.
    private AutopilotConfig _config
    {
        get
        {
            if (BaseBranchNow?.Invoke() is { Length: > 0 } now && !string.Equals(now, _cachedConfig.BaseBranch, StringComparison.Ordinal))
            {
                _cachedConfig = _cachedConfig with { BaseBranch = now };
            }

            return _cachedConfig;
        }
    }

    private IReadOnlyList<RelatedRepository>? _relatedRepositories;
    private readonly GitClient _git = options.Git;
    private readonly TriageStore _triageStore = new(options.ProjectRoot, options.DataFolder);
    private readonly string _projectRoot = Path.GetFullPath(options.ProjectRoot);

    /// <summary>
    /// Told when a gate waited for another task's build and test of the same base: the task, when the waiting began and
    /// how long it took. The pool sets it to store the time, which does not count against the task's hours (ADR 0052).
    /// </summary>
    public Action<string, DateTimeOffset, TimeSpan>? GateWaited { get; set; }

    /// <summary>Told (work item id, stage word) when an implement run enters the reviewer or the gate. The pool runner sets it to write the slot's stage.</summary>
    public Action<string, string>? StageReporter { get; set; }

    /// <summary>
    /// Awaited by the gate before an agent step of a fix round (work item id): the pool gives the task a slot again before any new task
    /// starts (<c>pool.maxTasksInFlight</c>, ADR 0272). Null, or a task that holds its slot, returns at once.
    /// </summary>
    public Func<string, CancellationToken, Task>? SlotWaiter { get; set; }

    private Task WaitForSlotAsync(string id, CancellationToken ct) => SlotWaiter?.Invoke(id, ct) ?? Task.CompletedTask;

    /// <summary>When set, every step of a run is stored (role, round, times, tokens, cost). Null stores nothing.</summary>
    public Runs.AgentRunRecorder? AgentRunRecorder { get; set; }

    /// <summary>Told (work item id, step or null) when the gate starts or ends one of its commands. The pool runner sets it to write the slot's step.</summary>
    public Action<string, GateStepNote?>? StepReporter { get; set; }

    private void ReportGateStep(string id, GateStepNote? note)
    {
        try { StepReporter?.Invoke(id, note); }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* The slot display is optional; a failing reporter never fails the run. */ }
    }

    private void ReportStage(string id, string stage)
    {
        try { StageReporter?.Invoke(id, stage); }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* The stage display is optional; a failing reporter never fails the run. */ }
    }

    public async Task<RunSummary> RunAsync(int? limit, CancellationToken ct)
    {
        var triage = await TriageAsync(null, ct).ConfigureAwait(false);
        var implemented = new List<ImplementResult>();
        var skipped = new List<string>();
        foreach (var entry in triage.Where(t => t.Triage?.Label == TriageLabel.AgentReady))
        {
            if (limit is { } max && implemented.Count >= max)
            {
                skipped.Add($"{entry.WorkItemId}: not started, the limit of {max} was reached.");
                continue;
            }

            var branch = await NamingTemplates.ExistingTaskBranchAsync(_config, entry.WorkItemId, _git.BranchExistsAsync, ct).ConfigureAwait(false);
            if (await _git.BranchExistsAsync(branch, ct).ConfigureAwait(false))
            {
                skipped.Add($"{entry.WorkItemId}: branch {branch} already exists from an earlier run.");
                continue;
            }

            implemented.Add(await ImplementAsync(entry.WorkItemId, ct).ConfigureAwait(false));
        }

        return new RunSummary(triage, implemented, skipped);
    }

    // The images of a tracker item, saved in the run folder of the task whose agents open them.
    // It also marks a UI task (the Spec rule), so the implementer is asked for proof of the change (ADR 0159).

    /// <summary>The paths the tool policy blocks for every run: the always-protected ones, the project's risk paths and its context files (ADR 0208).</summary>
    internal IReadOnlyList<string> BlockedPaths() => MergeGate.ProtectedPaths.Concat(_config.RiskPaths).Concat(ContextPaths.ProtectedPatterns(_config.Context)).Distinct(StringComparer.Ordinal).ToList();

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<string>> _labels = new(StringComparer.Ordinal);

    private async Task<IReadOnlyList<string>> LabelsAsync(string id, CancellationToken ct)
    {
        if (_labels.TryGetValue(id, out var known))
        {
            return known;
        }

        try
        {
            var item = await options.WorkItems.GetAsync(id, ct).ConfigureAwait(false);
            return _labels[id] = item?.Labels ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _titles = new(StringComparer.Ordinal);

    /// <summary>The title of the task as the tracker or the local list has it; null when it cannot be read.</summary>
    private async Task<string?> TitleAsync(string id, CancellationToken ct)
    {
        if (_titles.TryGetValue(id, out var known))
        {
            return known;
        }

        try
        {
            var item = await options.WorkItems.GetAsync(id, ct).ConfigureAwait(false);
            return item is null ? null : _titles[id] = item.Title ?? string.Empty;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>The configured setup, build and test command lines, trimmed, without empty or repeated ones.</summary>
    public static IReadOnlyList<string> ConfiguredCommands(AutopilotConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new[] { config.Commands?.Setup, config.Commands?.Build, config.Commands?.Test }
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c!.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static string BaseMissingMessage(string branch) =>
        $"Base branch \"{branch}\" does not exist, locally or as a remote-tracking branch. Create it, run 'git fetch', or set baseBranch in .autopilot/autopilot.json.";

    /// <summary>File in the run folder with the base branch and the full commit the run was built on.</summary>
    public const string BaseFileName = "base.txt";

    private bool _baseNoteWritten;

    /// <summary>
    /// Fetches the base branch from the project's remote before triage and implement (<c>fetchBeforeRun</c>). A failure
    /// is a warning in the run log and never stops the run.
    /// </summary>
    private async Task FetchBaseAsync(string branch, CancellationToken ct)
    {
        var warning = await BaseFetch.RunAsync(_config with { BaseBranch = branch }, _git, options.FetchBase, ct).ConfigureAwait(false);
        if (warning is not null)
        {
            Write("Warning: " + warning);
        }
    }

    private ProjectContext? _context;

    /// <summary>
    /// The base commit: the local branch, or origin/&lt;base&gt; when the local branch is behind it and has no commit of
    /// its own, else a remote-tracking branch (each with a note in the log).
    /// </summary>
    private async Task<string?> ResolveBaseAsync(string branch, CancellationToken ct)
    {
        await FetchBaseAsync(branch, ct).ConfigureAwait(false);
        var resolution = await _git.ResolveBaseAsync(branch, _config.Remote, ct).ConfigureAwait(false);
        var resolved = resolution?.Branch;
        if (resolved?.RemoteNote is { } note && !resolution!.UsesOrigin && !_baseNoteWritten)
        {
            _baseNoteWritten = true;
            Write("Note: base " + note);
        }

        if (resolved is not null)
        {
            Write($"Base: {branch} ({CommitId.Short(resolved.Commit, 12)})");
            if (resolution!.UsesOrigin)
            {
                Write("Note: " + resolution.Note + ".");
            }
            else if (resolution.StaleLocal)
            {
                Write($"Warning: {resolution.Note}. Push or merge the local commits so the branch contains {_config.Remote}/{_config.BaseBranch}, to build on the newer code.");
            }
        }

        return resolved?.Commit;
    }

    /// <summary>The context files and the knowledge base entries at the base commit, read once per commit.</summary>
    private async Task<ProjectContext> LoadContextAsync(string baseCommit, CancellationToken ct)
    {
        if (_context is { } cached && _contextCommit == baseCommit)
        {
            return cached;
        }

        var context = ProjectContext.Empty;
        if (_config.Context.Count > 0)
        {
            context = await ProjectContext.LoadAsync(_git, baseCommit, _config.Context, ct).ConfigureAwait(false);
            if (context.Files.Count > 0)
            {
                Write($"Project context: {context.Files.Count} file(s), {context.TotalChars} characters from {baseCommit[..Math.Min(12, baseCommit.Length)]}{(context.Truncated ? " (cut at the size limit)" : string.Empty)}");
            }
        }

        IReadOnlyList<Knowledge.KbEntry> knowledge = [];
        try
        {
            knowledge = await KbPromptSection.LoadAsync(_git, baseCommit, _projectRoot, _config.RepoAssets, ct, KbStorage.RootFor(_config, options.DataFolder), _config.RepoAssetFiles, Knowledge.HomeKnowledge.Resolve(_config), warn: message => Write($"Warning: {message}"), knowledgeFolder: _config.Kb?.Folder).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Write($"Warning: the knowledge base could not be read, the prompts go without it: {ex.Message}");
        }

        if (knowledge.Count > 0)
        {
            context = context with { Knowledge = knowledge };
            var covered = context.Files.Count(f => context.IsCoveredByKnowledge(f.Path));
            Write($"Knowledge base: {knowledge.Count} entr{(knowledge.Count == 1 ? "y" : "ies")}{(covered > 0 ? $", {covered} context file(s) already in it" : string.Empty)}");
        }

        _context = context;
        _contextCommit = baseCommit;
        return context;
    }

    private string? _contextCommit;

    private string ContextMissingMessage(ProjectContext context) =>
        $"These \"context\" paths do not exist in the base commit of \"{_config.BaseBranch}\": {string.Join(", ", context.Missing)}. " +
        "Context is read from the base commit, so commit the files there, or fix \"context\" in .autopilot/autopilot.json.";

    private static int NextRunNumber(string runFolder)
    {
        if (!Directory.Exists(runFolder))
        {
            return 1;
        }

        var numbers = Directory.EnumerateDirectories(runFolder)
            .Select(d => RunNumber().Match(Path.GetFileName(d)))
            .Where(m => m.Success)
            .Select(m => int.Parse(m.Groups[1].Value));
        return numbers.DefaultIfEmpty(0).Max() + 1;
    }

    private static async Task AppendRunLogAsync(string runFolder, int number, AgentRole role, AgentRunResult result, TimeProvider clock, CancellationToken ct)
    {
        var entry = new
        {
            timestamp = clock.GetUtcNow(),
            run = number,
            role = role.ToString().ToLowerInvariant(),
            succeeded = result.Succeeded,
            turns = result.Turns,
            usage = result.Usage,
            durationMs = (long)result.Duration.TotalMilliseconds,
            model = result.Model,
            error = result.Error,
            kind = result.Kind?.ToString(),
        };
        var line = JsonSerializer.Serialize(entry, RunLogOptions) + "\n";
        await File.AppendAllTextAsync(Path.Combine(runFolder, "runs.jsonl"), line, ct).ConfigureAwait(false);
    }

    private static readonly JsonSerializerOptions RunLogOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private async Task RemoveWorktreeIfPresentAsync(string path)
    {
        if (Directory.Exists(path))
        {
            await _git.RemoveWorktreeAsync(path, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static bool SamePath(string a, string b) => Paths.SamePathComparer.Same(a, b);

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private void Write(string line) => options.Log?.WriteLine(line);

    [GeneratedRegex(@"^(\d+)-")]
    private static partial Regex RunNumber();
}
