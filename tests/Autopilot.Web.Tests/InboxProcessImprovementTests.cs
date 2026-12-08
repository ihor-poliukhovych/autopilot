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
    public async Task A_task_labelled_person_is_listed_once_under_for_you_and_is_not_a_question_or_in_the_pool()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var person = tasks.Add("Record the demo video", "Only a person can do this.", ["person"]);
        tasks.Add("A plain task", "Build it.");

        var (_, forYou) = await ui.GetAsync(Inbox + "/for-you");
        var (_, waiting) = await ui.GetAsync(Inbox);
        var (status, _) = await ui.PostAsync("/api/projects/demo/pool", new { id = person.Number.ToString() });
        var (_, pool) = await ui.GetAsync("/api/projects/demo/pool");

        var item = Assert.Single(forYou.EnumerateArray());
        Assert.Equal("for-you", item.GetProperty("kind").GetString());
        Assert.Equal(person.Number.ToString(), item.GetProperty("id").GetString());
        Assert.Empty(waiting.EnumerateArray());
        Assert.Equal(System.Net.HttpStatusCode.Conflict, status);
        Assert.Empty(pool.EnumerateArray());
    }

    [Fact]
    public async Task A_group_run_skips_its_person_tasks()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var group = tasks.Add("Group", "g");
        var person = tasks.Add("Record the demo video", "p", ["person"]);
        var plain = tasks.Add("A plain task", "b");
        tasks.SetParent(person.Number, group.Number);
        tasks.SetParent(plain.Number, group.Number);

        var (status, _) = await ui.PostAsync($"/api/projects/demo/pool/group/{group.Number}/run", new { });
        var (_, pool) = await ui.GetAsync("/api/projects/demo/pool");

        Assert.Equal(System.Net.HttpStatusCode.OK, status);
        Assert.Equal([plain.Number.ToString()], pool.EnumerateArray().Select(e => e.GetProperty("id").GetString()));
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
