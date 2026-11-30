using System.Collections.Concurrent;
using Autopilot.Core.Analysis;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Onboarding;

namespace Autopilot.Web;

/// <summary>What the onboarding analysis may use at most: agent runs, steps and tokens.</summary>
public sealed record OnboardingEstimate(int AgentRuns, int MaxSteps, int MaxTokens);

/// <summary>The body of the start request; the analysis starts only when <see cref="Confirm"/> is true.</summary>
public sealed record OnboardingStartBody(bool? Confirm);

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
    public OnboardingStateView Start(ProjectScope scope, OnboardingStartBody? body)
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

            running = new OnboardingStateView(Running, "The analysis runs in the background. The project can be used meanwhile.", Estimate(), StartedAt: DateTimeOffset.UtcNow);
            entry.View = running;
        }

        var folder = scope.Project.RepositoryFolder;
        var run = new OnboardingAnalysisRun(analyst, new KbProposalStore(scope.Workspace, scope.Project.Key), entry.Budget, DefaultLimits);
        var token = lifetime.ApplicationStopping;
        _ = Task.Run(() => RunAsync(entry, run, folder, running.StartedAt, token), CancellationToken.None);
        return running;
    }

    private static async Task RunAsync(ProjectAnalysis entry, OnboardingAnalysisRun run, string folder, DateTimeOffset? started, CancellationToken token)
    {
        OnboardingStateView view;
        try
        {
            var result = await run.RunAsync(Facts(folder), token).ConfigureAwait(false);
            var (state, message) = result.Outcome switch
            {
                OnboardingRunOutcome.Completed => (Completed, $"The analysis finished with {result.Added} new knowledge base proposals to review."),
                OnboardingRunOutcome.SkippedBudget => (SkippedBudget, "The analysis was skipped: no agent run is left in the budget."),
                _ => (StoppedByLimit, $"The analysis stopped at its limit; {result.Added} proposals made before it were kept."),
            };
            view = new OnboardingStateView(state, message, Estimate(), result.Added, result.Dropped, result.StepsUsed, result.TokensUsed, started, DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            view = new OnboardingStateView(Failed, $"The analysis failed: {ex.Message}", Estimate(), StartedAt: started, FinishedAt: DateTimeOffset.UtcNow);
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
