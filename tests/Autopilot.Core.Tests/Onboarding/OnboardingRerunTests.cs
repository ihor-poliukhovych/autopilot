using Autopilot.Core.Analysis;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Onboarding;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Onboarding;

public sealed class OnboardingRerunTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly string _kb;
    private readonly KbProposalStore _store;

    public OnboardingRerunTests()
    {
        _kb = Directory.CreateDirectory(Path.Combine(_temp, "kb")).FullName;
        File.WriteAllText(Path.Combine(_kb, "entry.md"), "x");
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

    private static AnalystProposal P(string name, string? content = null, int step = 1, int tokens = 10) =>
        new(new KbProposal(KbProposalKind.NewEntry, $"docs/knowledge/{name}.md", content ?? $"text {name}", ["x"]), ["CLAUDE.md"], ["naming"], step, tokens);

    private static string[] Listing(string dir) => Directory.GetFileSystemEntries(dir, "*", SearchOption.AllDirectories).Order().ToArray();

    private OnboardingRerun Rerun(FakeOnboardingAnalyst a, Budget b, int steps = 5, int tokens = 1000) =>
        new(a, _store, b, new AnalystLimits(steps, tokens));

    private async Task AcceptFirstRun(params AnalystProposal[] proposals)
    {
        await new OnboardingAnalysisRun(new FakeOnboardingAnalyst(proposals, 1, 1), _store, new Budget(1), new AnalystLimits(5, 1000)).RunAsync(Facts);
        foreach (var p in _store.List(KbProposalStatus.Pending))
        {
            _store.Accept(p.Id);
        }
    }

    [Fact]
    public async Task Identical_output_to_the_accepted_entries_creates_no_proposal()
    {
        await AcceptFirstRun(P("a"), P("b"));
        var before = _store.List().Count;

        var result = await Rerun(new FakeOnboardingAnalyst([P("a"), P("b")], 2, 20), new Budget(1)).RunAsync(Facts);

        Assert.Equal(OnboardingRunOutcome.Completed, result.Outcome);
        Assert.Equal((0, 0, 2), (result.New, result.Changed, result.Unchanged));
        Assert.Equal(before, _store.List().Count);
        Assert.Empty(_store.List(KbProposalStatus.Pending));
    }

    [Fact]
    public async Task A_changed_fact_creates_exactly_one_pending_proposal_for_its_target_path()
    {
        await AcceptFirstRun(P("a"), P("b"));

        var result = await Rerun(new FakeOnboardingAnalyst([P("a"), P("b", "text b changed")], 2, 20), new Budget(1)).RunAsync(Facts);

        Assert.Equal((0, 1, 1), (result.New, result.Changed, result.Unchanged));
        var pending = Assert.Single(_store.List(KbProposalStatus.Pending));
        Assert.Equal("docs/knowledge/b.md", pending.TargetPath);
        Assert.Equal("text b changed", pending.Content);
    }

    [Fact]
    public async Task A_new_target_path_is_stored_as_new_and_pending_duplicates_are_skipped()
    {
        await AcceptFirstRun(P("a"));
        _store.Add(P("p").Proposal);

        var result = await Rerun(new FakeOnboardingAnalyst([P("a"), P("p"), P("c")], 1, 1), new Budget(1)).RunAsync(Facts);

        Assert.Equal((1, 0, 2), (result.New, result.Changed, result.Unchanged));
        var pending = _store.List(KbProposalStatus.Pending);
        Assert.Equal(["docs/knowledge/p.md", "docs/knowledge/c.md"], pending.Select(p => p.TargetPath));
        Assert.Contains("onboarding:file:CLAUDE.md", pending[1].SourceTaskIds);
    }

    [Fact]
    public async Task Same_path_with_a_different_kind_counts_as_changed()
    {
        await AcceptFirstRun(P("a"));
        var stale = new AnalystProposal(new KbProposal(KbProposalKind.MarkStale, "docs/knowledge/a.md", "text a", ["x"]), [], []);

        var result = await Rerun(new FakeOnboardingAnalyst([stale], 1, 1), new Budget(1)).RunAsync(Facts);

        Assert.Equal((0, 1, 0), (result.New, result.Changed, result.Unchanged));
    }

    [Fact]
    public async Task A_changed_proposal_rejected_before_is_dropped()
    {
        await AcceptFirstRun(P("a"));
        var rejected = _store.Add(P("a", "text a v2").Proposal)!;
        _store.Reject(rejected.Id);

        var result = await Rerun(new FakeOnboardingAnalyst([P("a", "text a v2")], 1, 1), new Budget(1)).RunAsync(Facts);

        Assert.Equal((0, 0, 0, 1), (result.New, result.Changed, result.Unchanged, result.Dropped));
        Assert.Empty(_store.List(KbProposalStatus.Pending));
    }

    [Fact]
    public async Task Empty_budget_skips_the_analyst()
    {
        var analyst = new FakeOnboardingAnalyst([P("a")], 1, 1);

        var result = await Rerun(analyst, new Budget(0)).RunAsync(Facts);

        Assert.Equal(OnboardingRunOutcome.SkippedBudget, result.Outcome);
        Assert.Equal(0, analyst.Calls);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task Step_limit_stops_the_rerun_and_keeps_only_proposals_within_bounds()
    {
        var analyst = new FakeOnboardingAnalyst([P("a", step: 5), P("b", step: 6)], 7, 100);
        var budget = new Budget(1);

        var result = await Rerun(analyst, budget, steps: 5).RunAsync(Facts);

        Assert.Equal(OnboardingRunOutcome.StoppedByStepLimit, result.Outcome);
        Assert.Equal(1, result.New);
        Assert.Single(_store.List());
        Assert.Equal((7, 100), (budget.Steps, budget.Tokens));
        Assert.Equal(new AnalystLimits(5, 1000), analyst.LastLimits);
    }

    [Fact]
    public async Task Token_limit_stops_the_rerun_and_keeps_only_proposals_within_bounds()
    {
        var analyst = new FakeOnboardingAnalyst([P("a", tokens: 900), P("b", tokens: 1200)], 2, 1500);

        var result = await Rerun(analyst, new Budget(1), tokens: 1000).RunAsync(Facts);

        Assert.Equal(OnboardingRunOutcome.StoppedByTokenLimit, result.Outcome);
        Assert.Equal(1, result.New);
        Assert.Single(_store.List());
    }

    [Fact]
    public async Task Rerun_writes_nothing_to_files()
    {
        await AcceptFirstRun(P("a"));
        var before = Listing(_kb);
        var contentBefore = File.ReadAllText(Path.Combine(_kb, "entry.md"));

        await Rerun(new FakeOnboardingAnalyst([P("a", "new text"), P("z")], 1, 1), new Budget(1)).RunAsync(Facts);

        Assert.Equal(before, Listing(_kb));
        Assert.Equal(contentBefore, File.ReadAllText(Path.Combine(_kb, "entry.md")));
    }
}
