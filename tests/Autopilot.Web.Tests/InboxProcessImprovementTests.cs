using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>A process-improvement task left outside the pool by the process review shows in the Inbox with its question (ADR 0057).</summary>
public sealed class InboxProcessImprovementTests
{
    private const string Inbox = "/api/projects/demo/inbox";
    private const string Body = "Problem: slow gate.\n\nShould the gate cache be shared between slots?";

    [Fact]
    public async Task A_process_improvement_task_outside_the_pool_shows_as_a_question()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var task = new LocalTaskService(ui.Workspace, "demo").Add("Share the gate cache", Body, ["process-improvement"]);

        var (_, items) = await ui.GetAsync(Inbox);

        var item = Assert.Single(items.EnumerateArray());
        Assert.Equal("question", item.GetProperty("kind").GetString());
        Assert.Equal(task.Number.ToString(), item.GetProperty("id").GetString());
        Assert.Equal("Should the gate cache be shared between slots?", item.GetProperty("question").GetProperty("question").GetString());
    }

    [Fact]
    public async Task An_answered_or_closed_process_improvement_task_is_not_in_the_inbox()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var answered = tasks.Add("A", Body + "\n\n## Answer from a person\nYes.", ["process-improvement"]);
        var closed = tasks.Add("B", Body, ["process-improvement"]);
        tasks.Close(closed.Number);

        var (_, items) = await ui.GetAsync(Inbox);

        Assert.Empty(items.EnumerateArray());
        Assert.NotEqual(answered.Number, closed.Number);
    }

    [Fact]
    public async Task A_parked_process_improvement_task_shows_as_parked_not_as_a_question()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var task = new LocalTaskService(ui.Workspace, "demo").Add("Share the gate cache", Body, ["process-improvement"]);
        new Autopilot.Core.Pool.PoolStateStore(ui.Workspace, "demo").Park(task.Number.ToString(), null, "The merge gate rejected the change.", DateTimeOffset.UtcNow);

        var (_, items) = await ui.GetAsync(Inbox);

        var item = Assert.Single(items.EnumerateArray());
        Assert.Equal("parked", item.GetProperty("kind").GetString());
        Assert.Equal(task.Number.ToString(), item.GetProperty("id").GetString());
        Assert.Contains("merge gate", item.GetProperty("parkReason").GetString());
    }

    [Fact]
    public async Task A_task_without_the_label_is_not_a_process_question()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        new LocalTaskService(ui.Workspace, "demo").Add("Plain", Body);

        var (_, items) = await ui.GetAsync(Inbox);

        Assert.Empty(items.EnumerateArray());
    }

    [Fact]
    public async Task A_person_led_process_improvement_task_is_not_a_pool_question()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.Add("Labelled", Body, ["process-improvement", "person"]);
        tasks.Add("Said so", "Being built now in a person-led session.\n\nDo not add this task to the pool.\n\nShould this go in?", ["process-improvement"]);

        var (_, items) = await ui.GetAsync(Inbox);

        Assert.Empty(items.EnumerateArray());
    }

    [Fact]
    public async Task A_question_the_master_decided_is_not_in_the_inbox_until_a_person_undoes_it()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var task = new LocalTaskService(ui.Workspace, "demo").Add("Share the gate cache", Body, ["process-improvement"]);
        var state = new Autopilot.Core.Pool.PoolStateStore(ui.Workspace, "demo");
        var decision = state.AddDecision(task.Number.ToString(), Autopilot.Core.Pool.DecisionKinds.ProcessImprovement, "Should it go in?", "Leave the task out of the pool.", "Not now.", null, DateTimeOffset.UtcNow);

        var (_, hidden) = await ui.GetAsync(Inbox);
        Assert.Empty(hidden.EnumerateArray());

        state.Revert(decision.Id, DateTimeOffset.UtcNow);
        var (_, back) = await ui.GetAsync(Inbox);
        Assert.Equal("question", Assert.Single(back.EnumerateArray()).GetProperty("kind").GetString());
    }
}
