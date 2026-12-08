using System.Text.Json;
using Autopilot.Core;

namespace Autopilot.AzureDevOps.Tests;

/// <summary>The parents of work items (epic, feature) are read through System.Parent and only read (ADR 0094).</summary>
public class AzureDevOpsGroupsTests
{
    private static string Batch(params string[] items) => "{\"count\":" + items.Length + ",\"value\":[" + string.Join(",", items) + "]}";

    private static string Item(int id, string type, string title, int? parent) =>
        "{\"id\":" + id + ",\"rev\":1,\"fields\":{\"System.Id\":" + id + ",\"System.Title\":\"" + title + "\",\"System.State\":\"Active\",\"System.WorkItemType\":\"" + type + "\""
        + (parent is null ? string.Empty : ",\"System.Parent\":" + parent) + "}}";

    private static FakeHandler Handler() => new FakeHandler()
        .On(HttpMethod.Post, $"{Ado.Org}/Shop/_apis/wit/wiql", Ado.WiqlJson(3, 4))
        .OnSequence(
            HttpMethod.Post,
            $"{Ado.Org}/Shop/_apis/wit/workitemsbatch",
            () => FakeHandler.JsonResponse(Batch(Item(3, "Task", "Write the parser", 2), Item(4, "Task", "Write the printer", 2))),
            () => FakeHandler.JsonResponse(Batch(Item(2, "Feature", "Reports", 1))),
            () => FakeHandler.JsonResponse(Batch(Item(1, "Epic", "Reporting", null))))
        .On(HttpMethod.Get, $"{Ado.Org}/Shop/_apis/wit/workItems/", "{\"count\":0,\"comments\":[]}");

    [Fact]
    public async Task The_parent_of_a_listed_item_is_its_parent_id()
    {
        var source = new AzureDevOpsWorkItemSource(Ado.Client(Handler()), Ado.Settings());

        var items = await source.ListOpenAsync(default);

        Assert.Equal(["2", "2"], items.Select(i => i.ParentId));
        Assert.Equal("task", items[0].ItemType);
    }

    [Fact]
    public async Task Ancestors_outside_the_query_are_read_level_by_level_with_their_own_parents()
    {
        var handler = Handler();
        var source = new AzureDevOpsWorkItemSource(Ado.Client(handler), Ado.Settings());
        var items = await source.ListOpenAsync(default);

        var groups = await source.ListAncestorsAsync(items, default);

        Assert.Equal(["2", "1"], groups.Select(g => g.Id));
        Assert.Equal("1", groups[0].ParentId);
        Assert.Null(groups[1].ParentId);
        Assert.Equal("epic", groups[1].ItemType);
        // One request for the second level and one for the third; the parent shared by two items is asked for once.
        var asked = handler.Requests.Where(r => r.Method == HttpMethod.Post).Skip(2).Select(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("ids").GetRawText()).ToList();
        Assert.Equal(["[2]", "[1]"], asked);
    }

    [Fact]
    public async Task Reading_the_groups_writes_nothing_to_the_tracker()
    {
        var handler = Handler();
        var source = new AzureDevOpsWorkItemSource(Ado.Client(handler), Ado.Settings());

        await source.ListAncestorsAsync(await source.ListOpenAsync(default), default);

        Assert.All(handler.Requests.Where(r => r.Method != HttpMethod.Get), r => Assert.True(r.Method == HttpMethod.Post && (r.Uri.AbsolutePath.EndsWith("/wiql", StringComparison.Ordinal) || r.Uri.AbsolutePath.EndsWith("/workitemsbatch", StringComparison.Ordinal))));
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Patch);
    }

    [Fact]
    public async Task Items_without_a_parent_ask_for_no_ancestors()
    {
        var handler = new FakeHandler().On(HttpMethod.Post, $"{Ado.Org}/Shop/_apis/wit/workitemsbatch", Batch(Item(9, "Task", "Alone", null)))
            .On(HttpMethod.Get, $"{Ado.Org}/Shop/_apis/wit/workItems/", "{\"count\":0,\"comments\":[]}");
        var source = new AzureDevOpsWorkItemSource(Ado.Client(handler), Ado.Settings());
        var alone = (await source.GetAsync("9", default))!;

        var groups = await source.ListAncestorsAsync([alone], default);

        Assert.Empty(groups);
        Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post);
    }
}
