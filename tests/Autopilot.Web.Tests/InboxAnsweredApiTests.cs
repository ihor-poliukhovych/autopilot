using Autopilot.Core.Tasks;
using Autopilot.Core.Pool;

namespace Autopilot.Web.Tests;

/// <summary>#573: the Inbox's "Answered by the master" group: what the pool master answered today, newest first.</summary>
public sealed class InboxAnsweredApiTests
{
    private const string Answered = "/api/projects/demo/inbox/answered";

    [Fact]
    public async Task Lists_todays_decisions_newest_first_without_undone_or_older_ones()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        new LocalTaskService(ui.Workspace, "demo").Add("Sort the list");  // 1
        var state = new PoolStateStore(ui.Workspace, "demo");
        var now = DateTimeOffset.Now;
        state.AddDecision("1", DecisionKinds.Answer, "Which order?", "Option A: by name", "Names are stable.", null, now.AddDays(-2));
        state.AddDecision("1", DecisionKinds.Failure, "The merge gate rejected the change (1 finding).", "Task problem, not Autopilot", "The test is wrong.", null, now.AddSeconds(-2));
        var undone = state.AddDecision("1", DecisionKinds.Answer, "Split it?", "Option B: no", "Small enough.", null, now.AddSeconds(-1));
        state.AddDecision("2", DecisionKinds.Answer, "Which colour?", "Option A: blue", "The design says blue.", null, now);
        Assert.True(state.Revert(undone.Id, now));

        var (_, items) = await ui.GetAsync(Answered);

        var list = items.EnumerateArray().ToArray();
        Assert.Equal(["2", "1"], list.Select(e => e.GetProperty("workItemId").GetString()));
        Assert.Equal("Sort the list", list[1].GetProperty("title").GetString());
        Assert.Equal("Task problem, not Autopilot", list[1].GetProperty("answer").GetString());
        Assert.Equal("The merge gate rejected the change (1 finding).", list[1].GetProperty("question").GetString());
        Assert.True(list[0].GetProperty("id").GetInt64() > 0);
    }
}
