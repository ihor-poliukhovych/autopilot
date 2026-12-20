using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Prompts;

namespace Autopilot.Core.Tests.Config;

public sealed class SecondOpinionConfigTests
{
    [Fact]
    public void Default_is_off_with_a_high_threshold()
    {
        var setting = new AutopilotConfig().SecondOpinion;

        Assert.False(setting.Enabled);
        Assert.Equal(RiskLevel.High, setting.MinRisk);
        Assert.Empty(ConfigLoader.Validate(new AutopilotConfig()));
    }

    [Fact]
    public void Enabled_without_a_model_is_a_problem()
    {
        var problems = ConfigLoader.Validate(new AutopilotConfig { SecondOpinion = new SecondOpinionConfig { Enabled = true } });

        Assert.Contains(problems, p => p.StartsWith("secondOpinion.model is empty", StringComparison.Ordinal));
    }

    [Fact]
    public void An_unknown_model_is_a_problem()
    {
        var problems = ConfigLoader.Validate(new AutopilotConfig { SecondOpinion = new SecondOpinionConfig { Enabled = true, Model = "no-such-model" } });

        Assert.Contains(problems, p => p.StartsWith("secondOpinion.model is \"no-such-model\"", StringComparison.Ordinal));
    }

    [Fact]
    public void The_reviewers_own_model_is_refused_because_a_second_opinion_must_differ()
    {
        var known = Autopilot.Core.Models.KnownModels.Default.Ids[0];
        var config = new AutopilotConfig
        {
            Roles = new RolesConfig { Reviewer = RoleConfig.ReviewerDefault with { Model = known } },
            SecondOpinion = new SecondOpinionConfig { Enabled = true, Model = known },
        };

        Assert.Contains(ConfigLoader.Validate(config), p => p.Contains("different model", StringComparison.Ordinal));
    }

    [Fact]
    public void A_different_known_model_is_valid()
    {
        var ids = Autopilot.Core.Models.KnownModels.Default.Ids;
        var config = new AutopilotConfig
        {
            Roles = new RolesConfig { Reviewer = RoleConfig.ReviewerDefault with { Model = ids[0] } },
            SecondOpinion = new SecondOpinionConfig { Enabled = true, Model = ids[1] },
        };

        Assert.Empty(ConfigLoader.Validate(config));
    }

    [Fact]
    public void Parser_keeps_only_cited_findings_and_at_most_five()
    {
        var findings = Enumerable.Range(1, 8).Select(i => (object)new { file = "src/A.cs", line = i, text = $"Problem {i}.", scenario = $"Input {i} fails.", fix = "Fix it." })
            .Prepend(new { file = "src/A.cs", text = "No line." }).ToArray();
        var run = new AgentRunResult(true, "", JsonSerializer.SerializeToElement(new { findings }), 1, TokenUsage.Zero, TimeSpan.Zero, "m", null);

        Assert.True(OutputParser.TryParseSecondOpinion(run, "m", out var opinion, out _));

        Assert.Equal(SecondOpinionConfig.MaxFindings, opinion.Findings.Count);
        Assert.All(opinion.Findings, f => Assert.True(f.Line >= 1));
        Assert.DoesNotContain(opinion.Findings, f => f.Text == "No line.");
    }

    [Fact]
    public void Parser_reads_the_three_answers_and_leaves_a_missing_or_blank_one_null()
    {
        var run = new AgentRunResult(true, "", JsonSerializer.SerializeToElement(new { findings = Array.Empty<object>(), meaningfulWin = " Yes, it fixes X. ", mergeRisk = "  " }), 1, TokenUsage.Zero, TimeSpan.Zero, "m", null);

        Assert.True(OutputParser.TryParseSecondOpinion(run, "m", out var opinion, out _));

        Assert.Equal("Yes, it fixes X.", opinion.MeaningfulWin);
        Assert.Null(opinion.MergeRisk);
        Assert.Null(opinion.Complexity);
    }

    [Fact]
    public void Parser_fails_on_an_answer_that_is_not_json()
    {
        var run = new AgentRunResult(true, "no json here", null, 1, TokenUsage.Zero, TimeSpan.Zero, "m", null);

        Assert.False(OutputParser.TryParseSecondOpinion(run, "m", out _, out var error));
        Assert.NotEmpty(error);
    }
}
