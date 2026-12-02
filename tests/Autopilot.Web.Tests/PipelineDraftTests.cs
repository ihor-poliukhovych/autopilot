using Autopilot.Core.Pool;
using Autopilot.Core.Runs;

namespace Autopilot.Web.Tests;

/// <summary>Task 626: "Review draft" only for a last run that really published a draft.</summary>
public sealed class PipelineDraftTests
{
    private static PipelineInput Run(string? outcome, string? gate = null, string? message = null, bool inPool = false,
        ParkedTask? parked = null, string? decision = null, string? state = null, bool filesMissing = false, string[]? labels = null) =>
        new(TrackerState: state, Labels: labels, TriageLabel: "agent-ready", HasRun: true, RunOutcome: outcome, GateVerdict: gate,
            HumanDecision: decision, InPool: inPool, Parked: parked, RunMessage: message, DraftFilesMissing: filesMissing);

    private static string StateOf(PipelineInput i, string step) => PipelineSteps.Dots(i).First(d => d.Step == step).State;

    private static (bool Due, string? Label, string? Short, string? Hint) Action(PipelineInput i) =>
        PipelineSteps.ActionOf(i, PipelineSteps.Dots(i));

    private static readonly ParkedTask WaitsFor515 =
        new("516", null, "depends on a task that did not finish (task 515 was parked)", DateTimeOffset.UtcNow);

    [Fact]
    public void Only_published_is_a_draft_outcome()
    {
        Assert.True(DraftOutcomes.Contains("published"));
        Assert.True(DraftOutcomes.Contains(Autopilot.Core.Pipeline.ImplementOutcome.Published));
        foreach (var other in new[] { "rejected", "failed", "notready", "notfound", "cancelled", "nochange", "stopped", "parked", "", null })
        {
            Assert.False(DraftOutcomes.Contains(other), other);
        }
    }

    [Fact]
    public void Published_run_with_passed_gate_shows_merge_current_and_review_draft()
    {
        var i = Run("published", "passed");
        Assert.Equal("current", StateOf(i, "Merge"));
        Assert.Equal((true, "Review draft"), PipelineSteps.ActionDue(PipelineSteps.Dots(i)));
        var a = Action(i);
        Assert.True(a.Due);
        Assert.Equal("Review draft", a.Label);
    }

    [Fact]
    public void Harness_rejected_run_without_gate_verdict_is_not_a_draft()
    {
        var i = Run("rejected", message: "Rejected by the harness: a file outside the writable paths");
        Assert.Equal("problem", StateOf(i, "Implement"));
        Assert.Equal("pending", StateOf(i, "Merge"));
        var a = Action(i);
        Assert.NotEqual("Review draft", a.Label);
        Assert.StartsWith("Rejected", a.Label);
    }

    [Fact]
    public void Stopped_slice_plan_names_the_slice_and_the_cause()
    {
        var i = Run("rejected", message: "The slice plan stopped at slice 1 of 3: the test command failed");
        Assert.Equal("problem", StateOf(i, "Implement"));
        Assert.Equal("pending", StateOf(i, "Merge"));
        Assert.Equal("Failed at slice 1: test command", Action(i).Label);
    }

    [Theory]
    [InlineData("failed", "Failed")]
    [InlineData("notready", "Not ready")]
    [InlineData("notfound", "Task not found")]
    [InlineData("cancelled", "Run cancelled")]
    [InlineData("nochange", "No changes made")]
    public void Other_outcomes_never_show_review_draft(string outcome, string text)
    {
        var i = Run(outcome);
        Assert.NotEqual("current", StateOf(i, "Merge"));
        var a = Action(i);
        Assert.NotEqual("Review draft", a.Label);
        Assert.StartsWith(text, a.Label);
        Assert.NotEqual("Review draft", PipelineSteps.ActionDue(PipelineSteps.Dots(i)).Label);
    }

    [Fact]
    public void Gate_rejected_run_says_the_gate_rejected_it()
    {
        var i = Run("published", "rejected");
        Assert.Equal("problem", StateOf(i, "Implement"));
        Assert.Equal("pending", StateOf(i, "Merge"));
        Assert.Equal("Rejected by the gate", Action(i).Label);
    }

    [Fact]
    public void Run_without_a_draft_is_current_when_the_pool_will_retry()
    {
        var i = Run("rejected", message: "x", inPool: true);
        Assert.Equal("current", StateOf(i, "Implement"));
        Assert.Equal("pending", StateOf(i, "Merge"));
    }

    [Fact]
    public void Parked_task_with_an_old_published_run_is_not_a_draft_and_gives_the_reason()
    {
        var i = Run("published", "passed", parked: WaitsFor515);
        Assert.NotEqual("current", StateOf(i, "Merge"));
        Assert.Equal("problem", StateOf(i, "Implement"));
        var a = Action(i);
        Assert.Equal("Parked: waits for #515", a.Label);
        Assert.False(string.IsNullOrEmpty(a.Hint));
        Assert.NotEqual("Review draft", a.Label);
    }

    [Fact]
    public void Parked_task_whose_last_run_stopped_shows_the_park_not_the_run()
    {
        var i = Run("rejected", message: "The slice plan stopped at slice 1 of 2: the test command failed", parked: WaitsFor515);
        Assert.Equal("Parked: waits for #515", Action(i).Label);
        Assert.Equal("pending", StateOf(i, "Merge"));
    }

    [Theory]
    [InlineData("merged", null, null)]
    [InlineData(null, "Closed", null)]
    [InlineData(null, null, "verified:dev")]
    public void Merged_task_stays_merged_never_review_draft(string? decision, string? state, string? label)
    {
        var i = Run("published", "passed", decision: decision, state: state, labels: label is null ? null : [label], parked: WaitsFor515);
        Assert.Equal("done", StateOf(i, "Merge"));
        Assert.NotEqual("Review draft", Action(i).Label);
        Assert.NotEqual("Review draft", PipelineSteps.ActionDue(PipelineSteps.Dots(i)).Label);
    }

    [Fact]
    public void Published_run_with_missing_draft_files_is_not_a_draft()
    {
        var i = Run("published", "passed", filesMissing: true);
        Assert.Equal("pending", StateOf(i, "Merge"));
        Assert.Equal("Draft files are missing", Action(i).Label);
    }

    [Fact]
    public void Header_counts_match_rows_with_action_due()
    {
        var rows = new[]
        {
            Run("published", "passed"),
            Run("published", "passed", parked: WaitsFor515),
            Run("rejected", message: "x", inPool: true),
            Run("failed"),
        };
        var due = rows.Count(r => Action(r).Due);
        var drafts = rows.Count(r => Action(r).Due && StateOf(r, "Merge") == "current");
        Assert.Equal(1, drafts);
        // Parked on another task is not waiting for a person; the failed run is.
        Assert.Equal(2, due);
    }
}
