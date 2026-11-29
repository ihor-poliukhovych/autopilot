using Autopilot.Core.Analysis;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Onboarding;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Onboarding;

public sealed class OnboardingAnalysisRunTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly string _repo;
    private readonly string _kb;
    private readonly KbProposalStore _store;

    public OnboardingAnalysisRunTests()
    {
        _repo = Directory.CreateDirectory(Path.Combine(_temp, "repo")).FullName;
        _kb = Directory.CreateDirectory(Path.Combine(_temp, "kb")).FullName;
        File.WriteAllText(Path.Combine(_repo, "a.txt"), "x");
        _store = new KbProposalStore(new Ws(Path.Combine(_temp, "ws")), "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class Budget(int runs) : IOnboardingBudget
    {
        public int Runs { get; private set; } = runs;
        public int Steps { get; private set; }
        public int Tokens { get; private set; }

        public bool TryConsumeRun()
        {
            if (Runs <= 0)
            {
                return false;
            }

            Runs--;
            return true;
        }

        public void RecordUsage(int steps, int tokens)
        {
            Steps += steps;
            Tokens += tokens;
        }
    }

    private static readonly OnboardingFacts Facts = new(
        [new StyleFact("naming", "PascalCase", 0.9, ["src/A.cs"])],
        new Dictionary<string, ConventionFinding>(),
        [new RepoAsset("CLAUDE.md", 10, RepoAssetGroup.RulesAndInstructions)]);

    private static AnalystProposal P(string name, int step = 1, int tokens = 10) =>
        new(new KbProposal(KbProposalKind.NewEntry, $"docs/knowledge/{name}.md", $"text {name}", ["x"]), ["CLAUDE.md"], ["naming"], step, tokens);

    private static string[] Listing(string dir) => Directory.GetFileSystemEntries(dir, "*", SearchOption.AllDirectories).Order().ToArray();

    private OnboardingAnalysisRun Run(FakeOnboardingAnalyst a, Budget b, int steps = 5, int tokens = 1000) =>
        new(a, _store, b, new AnalystLimits(steps, tokens));

    [Fact]
    public async Task Proposals_are_stored_pending_with_evidence_and_nothing_is_written_to_files()
    {
        var repoBefore = Listing(_repo);
        var kbBefore = Listing(_kb);
        var analyst = new FakeOnboardingAnalyst([P("a"), P("b")], 3, 200);
        var budget = new Budget(1);

        var result = await Run(analyst, budget).RunAsync(Facts);

        Assert.Equal(OnboardingRunOutcome.Completed, result.Outcome);
        Assert.Equal(2, result.Added);
        Assert.Equal(0, result.Dropped);
        Assert.Equal(0, budget.Runs);
        Assert.Equal((3, 200), (budget.Steps, budget.Tokens));
        Assert.Equal(new AnalystLimits(5, 1000), analyst.LastLimits);
        var stored = _store.List();
        Assert.All(stored, s => Assert.Equal(KbProposalStatus.Pending, s.Status));
        var first = _store.Get(stored[0].Id)!;
        Assert.Contains("onboarding:file:CLAUDE.md", first.SourceTaskIds);
        Assert.Contains("onboarding:fact:naming", first.SourceTaskIds);
        Assert.Contains("CLAUDE.md", first.Reason);
        Assert.Contains("naming", first.Reason);
        Assert.Equal(repoBefore, Listing(_repo));
        Assert.Equal(kbBefore, Listing(_kb));
    }

    [Fact]
    public async Task Duplicates_and_rejected_proposals_are_counted_as_dropped()
    {
        var rejected = _store.Add(new KbProposal(KbProposalKind.NewEntry, "docs/knowledge/r.md", "text r", ["1"]))!;
        _store.Reject(rejected.Id);
        var analyst = new FakeOnboardingAnalyst([P("a"), P("a"), P("r")], 1, 1);

        var result = await Run(analyst, new Budget(1)).RunAsync(Facts);

        Assert.Equal(1, result.Added);
        Assert.Equal(2, result.Dropped);
    }

    [Fact]
    public async Task Empty_budget_skips_the_analyst()
    {
        var analyst = new FakeOnboardingAnalyst([P("a")], 1, 1);

        var result = await Run(analyst, new Budget(0)).RunAsync(Facts);

        Assert.Equal(OnboardingRunOutcome.SkippedBudget, result.Outcome);
        Assert.Equal(0, analyst.Calls);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task Step_limit_stops_the_run_and_keeps_only_proposals_within_bounds()
    {
        var analyst = new FakeOnboardingAnalyst([P("a", step: 5), P("b", step: 6)], 7, 100);

        var result = await Run(analyst, new Budget(1), steps: 5).RunAsync(Facts);

        Assert.Equal(OnboardingRunOutcome.StoppedByStepLimit, result.Outcome);
        Assert.Equal(1, result.Added);
        Assert.Single(_store.List());
    }

    [Fact]
    public async Task Token_limit_stops_the_run_and_keeps_only_proposals_within_bounds()
    {
        var analyst = new FakeOnboardingAnalyst([P("a", tokens: 900), P("b", tokens: 1200)], 2, 1500);
        var budget = new Budget(1);

        var result = await Run(analyst, budget, tokens: 1000).RunAsync(Facts);

        Assert.Equal(OnboardingRunOutcome.StoppedByTokenLimit, result.Outcome);
        Assert.Equal(1, result.Added);
        Assert.Equal(1500, budget.Tokens);
    }
}
