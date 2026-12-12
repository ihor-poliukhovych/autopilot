using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Prompts;
using Autopilot.Core.Sync;

namespace Autopilot.Core.Tests;

/// <summary>Triage's detailed description of a badly described item (ADR 0156).</summary>
public sealed class TriageDetailedDescriptionTests
{
    private static readonly TriageDetail Detail = new("Export the orders as CSV again.", ["src/Export.cs writes no header"], ["The file starts with a header row"], ["Which separator?"]);

    private static object Answer(string? quality, object? detail) => new
    {
        label = "agent-ready",
        reason = "Clear enough.",
        acceptanceCriteria = new[] { "The export has a header" },
        risk = "low",
        descriptionQuality = quality,
        descriptionQualityReason = "One line.",
        detailedDescription = detail,
    };

    private static readonly object RawDetail = new { asked = Detail.Asked, context = Detail.Context, expected = Detail.Expected, openPoints = Detail.OpenPoints };

    private static AgentRunResult Run(object answer) =>
        new(true, "", JsonSerializer.SerializeToElement(answer), 1, TokenUsage.Zero, TimeSpan.Zero, "m", null);

    private static TriageResult Parse(object answer)
    {
        Assert.True(OutputParser.TryParseTriage(Run(answer), out var result, out var error), error);
        return result!;
    }

    [Fact]
    public void A_poor_text_keeps_its_detailed_description_and_an_ok_or_unnamed_one_drops_it()
    {
        var poor = Parse(Answer("poor", RawDetail));

        Assert.Equal(DescriptionQuality.Poor, poor.DescriptionQuality);
        Assert.Equal("One line.", poor.DescriptionQualityReason);
        Assert.Equal(Detail.Asked, poor.DetailedDescription!.Asked);
        Assert.Equal(Detail.Context, poor.DetailedDescription.Context);
        Assert.Null(Parse(Answer("ok", RawDetail)).DetailedDescription);
        var older = Parse(Answer(null, RawDetail));
        Assert.Equal(DescriptionQuality.Ok, older.DescriptionQuality);
        Assert.Null(older.DetailedDescription);
    }

    [Fact]
    public void The_schema_and_the_prompt_ask_for_it()
    {
        var schema = PromptLibrary.OutputSchema(AgentRole.Triage);

        Assert.Contains("\"descriptionQuality\"", schema, StringComparison.Ordinal);
        Assert.Contains("\"detailedDescription\"", schema, StringComparison.Ordinal);
        Assert.Contains("`detailedDescription`", PromptLibrary.SystemPrompt(AgentRole.Triage), StringComparison.Ordinal);
    }

    [Fact]
    public void The_build_and_review_prompts_carry_it_as_triages_reading()
    {
        var item = new WorkItem("7", "Fix the export", "", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "r", ["works"], RiskLevel.Low) { DetailedDescription = Detail };
        var commands = new CommandsConfig { Build = "b", Test = "t" };

        foreach (var prompt in new[]
        {
            PromptLibrary.ImplementerPrompt(item, triage, ["src/**"], commands),
            PromptLibrary.ReviewerPrompt(item, triage, "diff"),
        })
        {
            Assert.Contains("## Triage's reading of this work item", prompt, StringComparison.Ordinal);
            Assert.Contains("not the person's words", prompt, StringComparison.Ordinal);
            Assert.Contains("src/Export.cs writes no header", prompt, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("Triage's reading", PromptLibrary.ImplementerPrompt(item, triage with { DetailedDescription = null }, ["src/**"], commands), StringComparison.Ordinal);
    }

    [Fact]
    public void The_triaged_comment_has_the_section_only_when_there_is_a_detail()
    {
        var evt = new TaskEvent { Id = "1", Event = TaskEventNames.Triaged, Verdict = "agent-ready", Understanding = "Export again.", DetailedDescription = Detail };
        var settings = new SyncWriteBackConfig();

        var comment = TriagedComment.Build(new WriteBackRule(), settings, evt, 7, "42", "Fix the export")!;
        var without = TriagedComment.Build(new WriteBackRule(), settings, evt with { DetailedDescription = null }, 7, "42", "Fix the export")!;

        Assert.Contains("Detailed description (by Autopilot triage)\nWhat is asked:\nExport the orders as CSV again.", comment, StringComparison.Ordinal);
        Assert.Contains("- src/Export.cs writes no header", comment, StringComparison.Ordinal);
        Assert.Contains("- The file starts with a header row", comment, StringComparison.Ordinal);
        Assert.DoesNotContain("Detailed description", without, StringComparison.Ordinal);
    }
}
