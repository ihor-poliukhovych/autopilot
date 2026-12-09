using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Prompts;

namespace Autopilot.Cli.Tests;

/// <summary>Task 565: the triage verdict carries an optional slice plan of vertical slices.</summary>
public sealed class SlicePlanParserTests
{
    private static AgentRunResult Verdict(string label, object[] slices, bool reviewEachSlice = false) => FakeAgentRunner.Answer(new
    {
        label,
        reason = "Big but clear.",
        acceptanceCriteria = new[] { "works" },
        risk = "low",
        options = Array.Empty<string>(),
        recommended = 0,
        topic = "other",
        writePaths = new[] { "src/**" },
        slices,
        reviewEachSlice,
    });

    private static object Slice(string title, string description = "changes it end to end; a test proves it") => new { title, description };

    [Fact]
    public void An_agent_ready_verdict_with_a_slice_plan_parses_in_order()
    {
        var run = Verdict("agent-ready",
        [
            Slice("List one project's tasks in the API, page and test"),
            Slice("Filter the list by state, with its test"),
            Slice("Sort the list, with its test"),
        ], reviewEachSlice: true);

        Assert.True(OutputParser.TryParseTriage(run, out var triage, out var error), error);
        Assert.Equal(TriageLabel.AgentReady, triage.Label);
        Assert.Equal(
            ["List one project's tasks in the API, page and test", "Filter the list by state, with its test", "Sort the list, with its test"],
            triage.Slices!.Select(s => s.Title));
        Assert.Equal("changes it end to end; a test proves it", triage.Slices![0].Description);
        Assert.Equal(3, triage.SliceCount);
        Assert.True(triage.ReviewEachSlice);
    }

    [Fact]
    public void A_verdict_without_a_plan_has_no_slices_and_counts_as_one()
    {
        Assert.True(OutputParser.TryParseTriage(Verdict("agent-ready", []), out var triage, out _));

        Assert.Null(triage.Slices);
        Assert.Equal(1, triage.SliceCount);
        Assert.False(triage.ReviewEachSlice);
    }

    [Fact]
    public void A_needs_human_verdict_keeps_no_plan()
    {
        Assert.True(OutputParser.TryParseTriage(Verdict("needs-human", [Slice("one thing end to end"), Slice("another thing end to end")]), out var triage, out _));

        Assert.Null(triage.Slices);
    }

    [Fact]
    public void A_plan_of_layers_is_refused_as_not_vertical()
    {
        var run = Verdict("agent-ready", [Slice("Models"), Slice("Add the API layer"), Slice("UI")]);

        Assert.False(OutputParser.TryParseTriage(run, out _, out var error));
        Assert.StartsWith(OutputParser.SlicePlanRefused, error, StringComparison.Ordinal);
        Assert.Contains("is a layer, not a vertical slice", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Models")]
    [InlineData("data models first")]
    [InlineData("Add the API layer")]
    [InlineData("Build the UI")]
    [InlineData("All tests")]
    [InlineData("database migrations")]
    public void A_bare_layer_title_is_a_layer(string title)
    {
        Assert.True(OutputParser.IsLayer(title));
    }

    [Theory]
    [InlineData("One endpoint with its UI and test")]
    [InlineData("List one project's tasks in the API, page and test")]
    [InlineData("Show the current slice on the Pool page")]
    public void An_end_to_end_title_is_not_a_layer(string title)
    {
        Assert.False(OutputParser.IsLayer(title));
    }

    [Fact]
    public void A_plan_larger_than_the_gate_multiplier_is_refused_with_the_reason()
    {
        var run = Verdict("agent-ready", Enumerable.Range(1, 5).Select(i => Slice($"feature {i} end to end")).ToArray());

        Assert.True(OutputParser.TryParseTriage(run, out _, out _));
        Assert.False(OutputParser.TryParseTriage(run, out _, out var error, null, maxSlices: 4));
        Assert.StartsWith(OutputParser.SlicePlanRefused, error, StringComparison.Ordinal);
        Assert.Contains("at most 4", error, StringComparison.Ordinal);
        Assert.Contains("gate.maxSliceMultiplier", error, StringComparison.Ordinal);
        Assert.True(OutputParser.TryParseTriage(Verdict("agent-ready", Enumerable.Range(1, 4).Select(i => Slice($"feature {i} end to end")).ToArray()), out _, out _, null, maxSlices: 4));
    }

    [Fact]
    public void More_than_six_slices_are_refused()
    {
        var run = Verdict("agent-ready", Enumerable.Range(1, 7).Select(i => Slice($"feature {i} end to end")).ToArray());

        Assert.False(OutputParser.TryParseTriage(run, out _, out var error));
        Assert.Contains("at most 6", error, StringComparison.Ordinal);
    }

    [Fact]
    public void The_triage_prompt_asks_for_a_slice_plan_instead_of_needs_human_for_size()
    {
        var prompt = PromptLibrary.SystemPrompt(AgentRole.Triage);

        Assert.Contains("Size alone is never a reason for `needs-human`", prompt, StringComparison.Ordinal);
        Assert.Contains("never ask to split the item into new items", prompt, StringComparison.Ordinal);
        Assert.Contains("`slices`", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("It is large, risky", prompt, StringComparison.Ordinal);
        using var schema = JsonDocument.Parse(PromptLibrary.OutputSchema(AgentRole.Triage));
        Assert.True(schema.RootElement.GetProperty("properties").TryGetProperty("slices", out _));
        Assert.True(schema.RootElement.GetProperty("properties").TryGetProperty("reviewEachSlice", out _));
    }

    [Fact]
    public void The_slice_prompt_names_the_slice_and_the_plan()
    {
        var plan = new[] { new TriageSlice("Tracer end to end", "first"), new TriageSlice("Second feature end to end", "second"), new TriageSlice("Third", "third") };
        var item = new WorkItem("7", "Big", "Body", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "big", ["works"], RiskLevel.Low, Slices: plan);

        var prompt = PromptLibrary.ImplementerPrompt(item, triage, ["src/**"], new CommandsConfig { Build = "b", Test = "t" }, slice: new PromptLibrary.SliceStep(2, plan));

        Assert.Contains("Implement slice 2 of 3: Second feature end to end now.", prompt, StringComparison.Ordinal);
        Assert.Contains("1. Tracer end to end (done)", prompt, StringComparison.Ordinal);
        Assert.Contains("2. Second feature end to end (now)", prompt, StringComparison.Ordinal);
        Assert.Contains("3. Third (later)", prompt, StringComparison.Ordinal);
        Assert.Equal("slice 2 of 3: Second feature end to end", PromptLibrary.SliceLabel(2, 3, "Second feature end to end"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    public void The_config_loader_refuses_a_slice_multiplier_that_is_not_positive(int value)
    {
        var config = ConfigLoader.Parse($$"""{ "gate": { "maxSliceMultiplier": {{value}} } }""");

        Assert.Contains(ConfigLoader.Validate(config), p => p.StartsWith($"gate.maxSliceMultiplier is {value}", StringComparison.Ordinal));
    }

    [Fact]
    public void The_config_loader_reads_the_slice_multiplier()
    {
        var config = ConfigLoader.Parse("""{ "gate": { "maxSliceMultiplier": 3 } }""");

        Assert.Equal(3, config.Gate.MaxSliceMultiplier);
        Assert.DoesNotContain(ConfigLoader.Validate(config), p => p.Contains("maxSliceMultiplier", StringComparison.Ordinal));
    }
}
