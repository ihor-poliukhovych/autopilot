using System.Collections.Concurrent;
using Autopilot.Core.Analysis;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Onboarding;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>What the onboarding analysis may use at most: agent runs, steps and tokens.</summary>
public sealed record OnboardingEstimate(int AgentRuns, int MaxSteps, int MaxTokens);

/// <summary>The body of the start request; the analysis starts only when <see cref="Confirm"/> is true.</summary>
public sealed record OnboardingStartBody(bool? Confirm);

/// <summary>The body of "Set up from the repository": the ticked steps. A null <see cref="RepoAssets"/> leaves the assets alone.</summary>
public sealed record RepoSetupBody(bool? Conventions, bool? Style, string? RepoAssets, bool? Confirm);

/// <summary>The detected naming, or the error that stopped the git read.</summary>
public sealed record ConventionsDetection(DetectedNaming? Naming, string? Error);

/// <summary>The repository's agent files and the recommended choice, or the error that stopped the read.</summary>
public sealed record RepoAssetsDetection(RepoAssetsView? Assets, string? Recommended, string? Error);

/// <summary>The free detection, one part per open checklist item (null when the item is not open).</summary>
public sealed record RepoDetection(ConventionsDetection? Conventions, RepoAssetsDetection? RepoAssets);

/// <summary>The state of the onboarding analysis of one project.</summary>
public sealed record OnboardingStateView(
    string State,
    string Message,
    OnboardingEstimate Estimate,
    int? Added = null,
    int? Dropped = null,
    int? StepsUsed = null,
    int? TokensUsed = null,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? FinishedAt = null);

/// <summary>The analyst used until a real one is registered: it reports that the analysis is not available.</summary>
public sealed class NotAvailableOnboardingAnalyst : IOnboardingAnalyst
{
    public Task<AnalystResult> AnalyzeAsync(OnboardingFacts facts, AnalystLimits limits, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException(OnboardingOperations.NotAvailableMessage);
}

/// <summary>
/// Estimates, starts and reports the onboarding analysis of a project. The analysis runs in the background: the
/// start call returns at once and the project stays usable. It starts only with an explicit confirm.
/// The state is kept in memory for as long as the UI runs.
/// </summary>
public sealed class OnboardingOperations(IOnboardingAnalyst analyst, IHostApplicationLifetime lifetime)
{
    public const int DefaultAgentRuns = 1;
    public const int DefaultMaxSteps = 30;
    public const int DefaultMaxTokens = 200_000;

    public const string NotStarted = "not-started";
    public const string Running = "running";
    public const string Completed = "completed";
    public const string SkippedBudget = "skipped-budget";
    public const string StoppedByLimit = "stopped-by-limit";
    public const string Failed = "failed";
    public const string NotAvailable = "not-available";

    internal const string NotAvailableMessage = "The onboarding analysis is not available in this version of Autopilot yet.";

    public static AnalystLimits DefaultLimits { get; } = new(DefaultMaxSteps, DefaultMaxTokens);

    private readonly ConcurrentDictionary<string, ProjectAnalysis> _projects = new(StringComparer.Ordinal);

    public bool IsAvailable => analyst is not NotAvailableOnboardingAnalyst;

    public static OnboardingEstimate Estimate() => new(DefaultAgentRuns, DefaultLimits.MaxSteps, DefaultLimits.MaxTokens);

    public OnboardingStateView State(ProjectScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!IsAvailable)
        {
            return new OnboardingStateView(NotAvailable, NotAvailableMessage, Estimate());
        }

        return _projects.TryGetValue(scope.Project.Key, out var entry)
            ? entry.View
            : new OnboardingStateView(NotStarted, "The analysis has not been started.", Estimate());
    }

    /// <summary>Starts the analysis in the background and returns its state at once. Without a confirm it refuses.</summary>
    public OnboardingStateView Start(ProjectScope scope, OnboardingStartBody? body) => Start(scope, body, automatic: false);

    private OnboardingStateView Start(ProjectScope scope, OnboardingStartBody? body, bool automatic)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (body?.Confirm != true)
        {
            throw new ArgumentException("Confirm the estimated cost first: send { \"confirm\": true } to start the analysis.");
        }

        if (!IsAvailable)
        {
            return State(scope);
        }

        var entry = _projects.GetOrAdd(scope.Project.Key, _ => new ProjectAnalysis());
        OnboardingStateView running;
        lock (entry)
        {
            if (entry.View.State == Running)
            {
                return entry.View;
            }

            running = new OnboardingStateView(Running, "The analysis runs in the background. The project can be used meanwhile.", Estimate(), StartedAt: scope.Options.Clock.GetUtcNow());
            entry.View = running;
        }

        var folder = scope.Project.RepositoryFolder;
        var run = new OnboardingAnalysisRun(analyst, new KbProposalStore(scope.Workspace, scope.Project.Key), entry.Budget, DefaultLimits);
        var token = lifetime.ApplicationStopping;
        Action<OnboardingRunResult>? after = automatic ? result => AcceptStyleRule(scope, result) : null;
        _ = Task.Run(() => RunAsync(entry, run, folder, running.StartedAt, scope.Options.Clock, token, after), CancellationToken.None);
        return running;
    }

    /// <summary>
    /// Starts the analysis by itself after a project was added (ADR 0119), once and only when it is worth a paid run: the analysis is
    /// connected, the auto setup ran and has not settled the Style rule item, the item is still open, and the project's one run is
    /// unspent. When the run ends, a Code style proposal without a conflict is accepted into the workspace knowledge store.
    /// </summary>
    public bool StartAutomatic(ProjectScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!IsAvailable || _projects.ContainsKey(scope.Project.Key))
        {
            return false;
        }

        var auto = ProjectAutoSetupRunner.Read(scope.Project);
        if (auto is null || auto.DecisionFor(ProjectAutoSetup.StyleRuleItem) is not null)
        {
            return false;
        }

        if (ProjectChecklist.Build(scope, analysisAvailable: true).Items.First(i => i.Id == ProjectChecklist.StyleRule).State != ProjectChecklist.Open)
        {
            return false;
        }

        Start(scope, new OnboardingStartBody(true), automatic: true);
        return true;
    }

    // The decision about the proposal the automatic run made; a failure leaves the item open for a person.
    private static void AcceptStyleRule(ProjectScope scope, OnboardingRunResult result)
    {
        if (result.Outcome == OnboardingRunOutcome.SkippedBudget)
        {
            return;
        }

        try
        {
            StyleRuleAutoAccept.Apply(new ProjectRegistry(scope.Options.Workspace), scope.Project.Key, DateOnly.FromDateTime(scope.Options.Clock.GetLocalNow().DateTime));
            KbUpdateFlow.Invalidate(scope);
        }
        catch (Exception e) when (e is KbProposalException or WorkspaceException or IOException or UnauthorizedAccessException)
        {
            // The proposal stays open in the checklist for a person to accept.
        }
    }

    /// <summary>The free part of the setup: reads the git history and the agent files. No agent call, nothing is written.</summary>
    public static async Task<RepoDetection> DetectAsync(ProjectScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var open = ProjectChecklist.Build(scope).Items.Where(i => i.State == ProjectChecklist.Open).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var folder = scope.Project.RepositoryFolder;
        return new RepoDetection(
            open.Contains(ProjectChecklist.Conventions) ? await DetectNamingAsync(folder, ct).ConfigureAwait(false) : null,
            open.Contains(ProjectChecklist.RepoAssetsReviewed) ? DetectAssets(folder) : null);
    }

    /// <summary>
    /// Applies the ticked steps after the person's confirm and returns the new checklist: the detected naming templates
    /// (only into templates that are not set yet), the analysis (a paid agent run, only when ticked) and the assets choice.
    /// </summary>
    public async Task<ChecklistView> SetUpAsync(ProjectScope scope, RepoSetupBody? body, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (body?.Confirm != true)
        {
            throw new ArgumentException("Confirm the setup first: send { \"confirm\": true } with the steps to apply.");
        }

        var assets = body.RepoAssets;
        if (assets is not null && !Autopilot.Core.Config.RepoAssets.All.Contains(assets, StringComparer.Ordinal))
        {
            throw new ArgumentException($"repoAssets must be one of: {string.Join(", ", Autopilot.Core.Config.RepoAssets.All)}.");
        }

        DetectedNaming? naming = null;
        if (body.Conventions == true)
        {
            var detected = await DetectNamingAsync(scope.Project.RepositoryFolder, ct).ConfigureAwait(false);
            naming = detected.Naming ?? throw new ArgumentException(detected.Error);
        }

        if (naming is { Any: true } || assets is not null)
        {
            SaveSettings(scope, naming, assets);
        }

        if (assets == Autopilot.Core.Config.RepoAssets.None)
        {
            scope = ProjectChecklist.MarkRepoAssetsReviewed(scope, new ProjectRegistry(scope.Options.Workspace));
        }

        if (body.Style == true)
        {
            Start(scope, new OnboardingStartBody(true));
        }

        return ProjectChecklist.Build(scope, IsAvailable);
    }

    /// <summary>The same load, check and save the Settings page uses, changing only the given values.</summary>
    private static void SaveSettings(ProjectScope scope, DetectedNaming? naming, string? assets)
    {
        var current = ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder);
        static string? Fill(string? saved, DetectedTemplate? detected) =>
            string.IsNullOrWhiteSpace(saved) ? detected?.Template ?? saved : saved;
        var config = current with
        {
            BranchTemplate = Fill(current.BranchTemplate, naming?.Branch),
            CommitTemplate = Fill(current.CommitTemplate, naming?.Commit),
            PrTitleTemplate = Fill(current.PrTitleTemplate, naming?.PullRequestTitle),
            RepoAssets = assets ?? current.RepoAssets,
        };
        List<string> problems = [.. ConfigLoader.Validate(config), .. SetupService.LegalBranchProblems(config)];
        if (problems.Count > 0)
        {
            throw new SetupRefusedException(problems);
        }

        ConfigLoader.Save(config, scope.Project.RepositoryFolder, scope.DataFolder);
        scope.Options.ListCache.Invalidate(scope.Project.Key);
    }

    private static async Task<ConventionsDetection> DetectNamingAsync(string folder, CancellationToken ct)
    {
        const string Unreadable = "Could not read the git history: ";
        try
        {
            // The reader treats a failed git call as an empty history, so a folder git cannot read is found out first.
            var probe = await GitClient.RunAsync(folder, ["rev-parse", "--git-dir"], ct).ConfigureAwait(false);
            if (!probe.Succeeded)
            {
                return new ConventionsDetection(null, Unreadable + "git does not read this folder as a repository.");
            }

            var input = await ConventionGitReader.ReadAsync(folder, null, ct).ConfigureAwait(false);
            return new ConventionsDetection(RepositorySetup.Naming(ConventionDetector.Detect(input)), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ConventionsDetection(null, Unreadable + ex.Message);
        }
    }

    private static RepoAssetsDetection DetectAssets(string folder)
    {
        try
        {
            var view = SetupService.RepoAssetsOf(folder);
            var groups = view.Groups.Where(g => g.Files.Count > 0).Select(g => Enum.Parse<RepoAssetGroup>(g.Group));
            return new RepoAssetsDetection(view, RepositorySetup.RecommendedRepoAssets(groups), null);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return new RepoAssetsDetection(null, null, "Could not read the agent files: " + ex.Message);
        }
    }

    private static async Task RunAsync(ProjectAnalysis entry, OnboardingAnalysisRun run, string folder, DateTimeOffset? started, TimeProvider clock, CancellationToken token, Action<OnboardingRunResult>? after = null)
    {
        OnboardingStateView view;
        try
        {
            var result = await run.RunAsync(Facts(folder), token).ConfigureAwait(false);
            after?.Invoke(result);
            var (state, message) = result.Outcome switch
            {
                OnboardingRunOutcome.Completed => (Completed, $"The analysis finished with {result.Added} new knowledge base proposals to review."),
                OnboardingRunOutcome.SkippedBudget => (SkippedBudget, "The analysis was skipped: no agent run is left in the budget."),
                _ => (StoppedByLimit, $"The analysis stopped at its limit; {result.Added} proposals made before it were kept."),
            };
            view = new OnboardingStateView(state, message, Estimate(), result.Added, result.Dropped, result.StepsUsed, result.TokensUsed, started, clock.GetUtcNow());
        }
        catch (Exception ex)
        {
            view = new OnboardingStateView(Failed, $"The analysis failed: {ex.Message}", Estimate(), StartedAt: started, FinishedAt: clock.GetUtcNow());
        }

        lock (entry)
        {
            entry.View = view;
        }
    }

    private static OnboardingFacts Facts(string folder)
    {
        IReadOnlyList<StyleFact> style = Directory.Exists(folder) ? StyleEditorConfig.ReadFacts(folder) : [];
        IReadOnlyList<RepoAsset> assets = Directory.Exists(folder) ? RepoAssetDetector.Detect(folder) : [];
        return new OnboardingFacts(style, new Dictionary<string, ConventionFinding>(), assets);
    }

    private sealed class ProjectAnalysis
    {
        public OnboardingStateView View { get; set; } = new(NotStarted, "The analysis has not been started.", Estimate());

        public RunBudget Budget { get; } = new(DefaultAgentRuns);
    }

    /// <summary>The agent runs one project may spend on the onboarding analysis while the UI runs.</summary>
    private sealed class RunBudget(int runs) : IOnboardingBudget
    {
        private int _left = runs;

        public bool TryConsumeRun() => Interlocked.Decrement(ref _left) >= 0;

        public void RecordUsage(int steps, int tokens)
        {
        }
    }
}
