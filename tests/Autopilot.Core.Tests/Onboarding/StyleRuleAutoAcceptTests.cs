using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Onboarding;
using Autopilot.Core.Onboarding.Prompts;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests.Onboarding;

/// <summary>ADR 0119: a Code style proposal without a conflict is accepted into the workspace store, with an undo; one with a conflict waits.</summary>
public sealed class StyleRuleAutoAcceptTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 12, 8);
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly ProjectRegistry _registry;
    private readonly string _repo;
    private readonly string _data;
    private readonly KbProposalStore _store;

    public StyleRuleAutoAcceptTests()
    {
        _repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(_repo, ".git"));
        _registry = new ProjectRegistry(new Workspace.Workspace(Path.Combine(_temp, "ws")));
        _registry.Add(new NewProject("demo", _repo));
        _data = _registry.Workspace.ProjectFolder("demo");
        ConfigLoader.Save(new AutopilotConfig(), _repo, _data);
        _store = new KbProposalStore(_registry.Workspace, "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private string StoreFile => Path.Combine(KbStorage.WorkspaceRoot(_data), "docs", "knowledge", "rules", "code-style.md");

    private long Propose(params string[] conflicts)
    {
        var kind = OnboardingProposalKinds.CodeStyle;
        var proposal = new KbProposal(KbProposalKind.NewEntry, kind.TargetPath, ProposalsParser.EntryText(kind, "Code style", "Use file-scoped namespaces."), [kind.Id], "r");
        var produced = new AnalystProposal(proposal, ["a.cs"], ["namespaces"], Conflicts: conflicts);
        var evidence = new OnboardingAnalysisRun(new FakeOnboardingAnalyst([produced], 1, 1), _store, new Budget(), new AnalystLimits(30, 1000));
        evidence.RunAsync(new OnboardingFacts([], new Dictionary<string, Autopilot.Core.Analysis.ConventionFinding>(), [])).GetAwaiter().GetResult();
        return _store.List(KbProposalStatus.Pending).Single().Id;
    }

    private sealed class Budget : IOnboardingBudget
    {
        public bool TryConsumeRun() => true;

        public void RecordUsage(int steps, int tokens)
        {
        }
    }

    [Fact]
    public void A_proposal_without_a_conflict_goes_into_the_workspace_store_and_not_the_repository()
    {
        var id = Propose();

        var decision = StyleRuleAutoAccept.Apply(_registry, "demo", Today);

        Assert.Equal(AutoSetupOutcomes.Applied, decision.Outcome);
        Assert.True(File.Exists(StoreFile));
        Assert.False(File.Exists(Path.Combine(_repo, "docs", "knowledge", "rules", "code-style.md")));
        Assert.Equal(KbProposalStatus.Accepted, _store.Get(id)!.Status);
        Assert.Equal(decision, ProjectAutoSetupRunner.Read(_registry.Get("demo")!)!.DecisionFor(ProjectAutoSetup.StyleRuleItem));
        Assert.NotNull(KbStorage.RootFor(new AutopilotConfig(), _data));
    }

    [Fact]
    public void A_proposal_with_a_conflict_stays_pending_and_names_the_rule()
    {
        var id = Propose("CLAUDE.md: tabs for indentation");

        var decision = StyleRuleAutoAccept.Apply(_registry, "demo", Today);

        Assert.Equal(AutoSetupOutcomes.NeedsPerson, decision.Outcome);
        Assert.Contains("CLAUDE.md: tabs for indentation", decision.Reason);
        Assert.False(File.Exists(StoreFile));
        Assert.Equal(KbProposalStatus.Pending, _store.Get(id)!.Status);
        Assert.Null(KbStorage.RootFor(new AutopilotConfig(), _data));
    }

    [Fact]
    public void Undo_deletes_an_unchanged_rule_and_rejects_the_proposal()
    {
        var id = Propose();
        StyleRuleAutoAccept.Apply(_registry, "demo", Today);

        ProjectAutoSetupRunner.Undo(_registry, "demo");

        Assert.False(File.Exists(StoreFile));
        Assert.Equal(KbProposalStatus.Rejected, _store.Get(id)!.Status);
    }

    [Fact]
    public void Undo_keeps_a_rule_a_person_edited()
    {
        var id = Propose();
        StyleRuleAutoAccept.Apply(_registry, "demo", Today);
        File.AppendAllText(StoreFile, "\nMine.\n");

        ProjectAutoSetupRunner.Undo(_registry, "demo");

        Assert.True(File.Exists(StoreFile));
        Assert.Equal(KbProposalStatus.Accepted, _store.Get(id)!.Status);
    }

    [Fact]
    public async Task Analyzing_again_keeps_the_accepted_rule_in_the_summary()
    {
        Propose();
        StyleRuleAutoAccept.Apply(_registry, "demo", Today);

        var record = await ProjectAutoSetupRunner.RunAsync(_registry, "demo", CancellationToken.None);

        Assert.NotNull(record.DecisionFor(ProjectAutoSetup.StyleRuleItem)?.Undo);
    }

    [Fact]
    public void The_analyst_output_carries_conflicts_into_the_proposal_sources()
    {
        var json = """{"proposals":[{"kind":"code-style-rule","body":"b","files":["a"],"facts":["f"],"conflicts":["AGENTS.md: spaces"]}]}""";

        var parsed = ProposalsParser.Parse(json).Single();

        Assert.Equal(["AGENTS.md: spaces"], parsed.Conflicts);
    }

    [Fact]
    public void The_prompt_gives_the_rule_files_and_asks_for_conflicts()
    {
        File.WriteAllText(Path.Combine(_repo, "CLAUDE.md"), "Use tabs.");
        Directory.CreateDirectory(Path.Combine(_repo, ".claude", "rules"));
        File.WriteAllText(Path.Combine(_repo, ".claude", "rules", "a.md"), "Rule A.");

        var rules = RepositoryRuleFiles.Read(_repo);
        var prompt = AnalystPrompt.Build(new OnboardingFacts([], new Dictionary<string, Autopilot.Core.Analysis.ConventionFinding>(), []), new RepositorySample([], 0), rules);

        Assert.Equal(["CLAUDE.md", ".claude/rules/a.md"], rules.Select(r => r.RelativePath));
        Assert.Contains("## Repository rule files", prompt);
        Assert.Contains("Use tabs.", prompt);
        Assert.Contains("\"conflicts\"", prompt);
    }
}
