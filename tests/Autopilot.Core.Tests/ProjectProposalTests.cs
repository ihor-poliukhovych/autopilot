using Autopilot.Core.Analysis;
using Autopilot.Core.Config;

namespace Autopilot.Core.Tests;

public sealed class ProjectProposalTests
{
    private static ConventionFinding Finding(string value, double confidence = 1) => new(value, confidence, [], 0.9);

    private static ConventionProposal Proposal(bool hasHistory, ConventionFinding branch, ConventionFinding commit, ConventionFinding pr)
    {
        var none = Finding("", 0);
        return new ConventionProposal(hasHistory, null, none, branch, commit, pr, none, none, none, none, none, none);
    }

    [Fact]
    public void WithConventions_without_history_keeps_config()
    {
        var config = new AutopilotConfig();
        Assert.Same(config, ProjectProposal.WithConventions(config, null));
    }

    [Fact]
    public void WithConventions_writes_detected_templates()
    {
        var c = Proposal(true, Finding("feature/<id>-<slug>"), Finding(ConventionDetector.CommitIdSubject), Finding(ConventionDetector.CommitConventional));

        var config = ProjectProposal.WithConventions(new AutopilotConfig(), c);

        Assert.Equal("feature/{id}-{slug}", config.BranchTemplate);
        Assert.Equal("#{id} {subject}", config.CommitTemplate);
        Assert.Equal("{type}: {title}", config.PrTitleTemplate);
    }

    [Fact]
    public void ApplySets_sets_known_keys()
    {
        var config = ProjectProposal.ApplySets(new AutopilotConfig(), ["baseBranch=develop", "commands.build=make", "COMMANDS.TEST=make test", "commitTemplate=#{id} {subject}"]);

        Assert.Equal("develop", config.BaseBranch);
        Assert.Equal("make", config.Commands.Build);
        Assert.Equal("make test", config.Commands.Test);
        Assert.Equal("#{id} {subject}", config.CommitTemplate);
    }

    [Fact]
    public void ApplySets_unknown_key_throws_with_key_list()
    {
        var ex = Assert.Throws<ProposalException>(() => ProjectProposal.ApplySets(new AutopilotConfig(), ["nope=1"]));

        Assert.Contains("--set key \"nope\" is not known.", ex.Message);
        Assert.Contains(string.Join(", ", ProjectProposal.SettableKeys), ex.Message);
    }

    [Fact]
    public void ApplySets_invalid_value_throws()
    {
        var ex = Assert.Throws<ProposalException>(() => ProjectProposal.ApplySets(new AutopilotConfig(), ["baseBranch=a b", "novalue"]));

        Assert.Contains("baseBranch \"a b\" is not a branch name: give one name without spaces.", ex.Message);
        Assert.Contains("--set \"novalue\" must look like key=value.", ex.Message);
    }

    [Fact]
    public void Describe_lists_templates_and_build_commands()
    {
        var config = new AutopilotConfig { BaseBranch = "main", Commands = new CommandsConfig { Build = "make", Test = "" } };

        var text = ProjectProposal.Describe(config, null);

        Assert.StartsWith("Here is what was found:", text);
        Assert.Contains("Base branch: main", text);
        Assert.Contains("Build:     make", text);
        Assert.Contains("Test:      (none)", text);
        Assert.Contains("plain subject (no template)", text);
    }
}
