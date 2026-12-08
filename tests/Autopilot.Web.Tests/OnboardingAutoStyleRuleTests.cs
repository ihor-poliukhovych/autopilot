using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Onboarding;
using Autopilot.Core.Workspace;
using Autopilot.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Autopilot.Web.Tests;

/// <summary>ADR 0119: the analysis starts by itself once for a new project, and its Code style proposal is accepted into the workspace store unless it conflicts.</summary>
public sealed class OnboardingAutoStyleRuleTests
{
    private sealed class Analyst(params string[] conflicts) : IOnboardingAnalyst
    {
        public int Calls;

        public Task<AnalystResult> AnalyzeAsync(OnboardingFacts facts, AnalystLimits limits, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            var kind = OnboardingProposalKinds.CodeStyle;
            var proposal = new KbProposal(KbProposalKind.NewEntry, kind.TargetPath, ProposalsParser.EntryText(kind, "Code style", "Use spaces."), [kind.Id], "r");
            return Task.FromResult(new AnalystResult([new AnalystProposal(proposal, ["a.cs"], ["indent"], Conflicts: conflicts)], 3, 100));
        }
    }

    private static async Task<(WebApplication App, OnboardingOperations Ops, ProjectScope Scope)> HostAsync(UiFixture ui, IOnboardingAnalyst analyst)
    {
        var app = WebUi.Build(ui.Options, b =>
        {
            b.WebHost.UseTestServer();
            b.Services.AddSingleton(analyst);
        });
        await app.StartAsync();
        // The auto setup that adding a project runs; it leaves the Style rule item to the analysis.
        await ProjectAutoSetupRunner.RunAsync(new ProjectRegistry(ui.Options.Workspace), "demo", CancellationToken.None);
        var scope = app.Services.GetRequiredService<ProjectScopes>().Get("demo");
        return (app, app.Services.GetRequiredService<OnboardingOperations>(), scope);
    }

    private static async Task<AutoSetupDecision> WaitForDecisionAsync(UiFixture ui)
    {
        AutoSetupDecision? decision = null;
        await Wait.UntilAsync(() =>
        {
            decision = ProjectAutoSetupRunner.Read(new ProjectRegistry(ui.Options.Workspace).Get("demo")!)?.DecisionFor(ProjectAutoSetup.StyleRuleItem);
            return Task.FromResult(decision is not null);
        }, "the auto setup decision about the style rule");
        return decision!;
    }

    [Fact]
    public async Task A_proposal_without_a_conflict_is_accepted_into_the_workspace_once()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var analyst = new Analyst();
        var (app, ops, scope) = await HostAsync(ui, analyst);
        await using var _ = app;

        Assert.True(ops.StartAutomatic(scope));
        var decision = await WaitForDecisionAsync(ui);

        Assert.Equal(AutoSetupOutcomes.Applied, decision.Outcome);
        var file = Path.Combine(KbStorage.WorkspaceRoot(ui.Workspace.ProjectFolder("demo")), "docs", "knowledge", "rules", "code-style.md");
        Assert.True(File.Exists(file));
        Assert.False(File.Exists(Path.Combine(ui.RepoFolder, "docs", "knowledge", "rules", "code-style.md")));
        var checklist = ProjectChecklist.Build(new ProjectScope(ui.Options, new ProjectRegistry(ui.Options.Workspace).Get("demo")!));
        Assert.Equal(ProjectChecklist.Done, checklist.Items.Single(i => i.Id == ProjectChecklist.StyleRule).State);
        Assert.NotNull(checklist.AutoSetup);
        Assert.False(ops.StartAutomatic(scope), "the analysis runs once");
        Assert.Equal(1, analyst.Calls);
    }

    [Fact]
    public async Task A_proposal_with_a_conflict_stays_open_and_the_item_names_the_rule()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var (app, ops, scope) = await HostAsync(ui, new Analyst("CLAUDE.md: tabs"));
        await using var _ = app;

        Assert.True(ops.StartAutomatic(scope));
        var decision = await WaitForDecisionAsync(ui);

        Assert.Equal(AutoSetupOutcomes.NeedsPerson, decision.Outcome);
        var item = ProjectChecklist.Build(new ProjectScope(ui.Options, new ProjectRegistry(ui.Options.Workspace).Get("demo")!)).Items.Single(i => i.Id == ProjectChecklist.StyleRule);
        Assert.Equal(ProjectChecklist.Open, item.State);
        Assert.Contains("CLAUDE.md: tabs", item.Detail);
    }

    [Fact]
    public async Task Without_a_connected_analysis_nothing_starts()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var app = WebUi.Build(ui.Options, b => b.WebHost.UseTestServer());
        await app.StartAsync();
        await using var _ = app;
        await ProjectAutoSetupRunner.RunAsync(new ProjectRegistry(ui.Options.Workspace), "demo", CancellationToken.None);

        Assert.False(app.Services.GetRequiredService<OnboardingOperations>().StartAutomatic(app.Services.GetRequiredService<ProjectScopes>().Get("demo")));
    }
}
