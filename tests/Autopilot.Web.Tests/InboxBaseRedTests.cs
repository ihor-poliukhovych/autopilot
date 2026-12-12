using Autopilot.Core.Gate;

namespace Autopilot.Web.Tests;

/// <summary>A red base commit is one Inbox item for the commit, not one per task (ADR 0162).</summary>
public sealed class InboxBaseRedTests
{
    private const string Inbox = "/api/projects/demo/inbox";

    [Fact]
    public async Task A_red_base_is_one_inbox_item_per_commit_however_many_tasks_saw_it()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var store = new BaseRedStore(ui.Workspace.ProjectFolder("demo"));
        var since = new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
        store.Raise(new BaseRedFact("96321f06be6f0000", 23, ["A.One", "B.Two"]), "970", since);
        store.Raise(new BaseRedFact("96321f06be6f0000", 23, ["A.One", "B.Two"]), "993", since.AddMinutes(5));

        var (_, items) = await ui.GetAsync(Inbox);

        var item = Assert.Single(items.EnumerateArray());
        Assert.Equal("base-red", item.GetProperty("kind").GetString());
        Assert.Equal("96321f06be6f0000", item.GetProperty("id").GetString());
        Assert.Contains("The base is red: 23 tests", item.GetProperty("title").GetString());
        Assert.Contains("A.One, B.Two", item.GetProperty("parkReason").GetString());

        store.Raise(new BaseRedFact("aaaaaaaaaaaa1111", 1, []), "994", since.AddHours(1));
        var (_, two) = await ui.GetAsync(Inbox);
        Assert.Equal(2, two.GetArrayLength());

        store.ClearAll();
        var (_, none) = await ui.GetAsync(Inbox);
        Assert.Empty(none.EnumerateArray());
    }
}
