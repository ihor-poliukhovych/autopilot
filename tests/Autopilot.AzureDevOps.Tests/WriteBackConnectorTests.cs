using System.Text.Json;
using Autopilot.Core.Sync;

namespace Autopilot.AzureDevOps.Tests;

/// <summary>The Azure DevOps side of <c>sync.writeBack</c> (ADR 0073) against a fake HTTP handler: nothing reaches a real organisation.</summary>
public class WriteBackConnectorTests
{
    private const string ItemUrl = Ado.Org + "/Shop/_apis/wit/workitems/42";
    private const string CommentsUrl = Ado.Org + "/Shop/_apis/wit/workItems/42/comments";
    private const string Key = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static string Batch(string state = "New", string tags = "autopilot") =>
        "{\"count\":1,\"value\":[{\"id\":42,\"rev\":5,\"fields\":{\"System.Id\":42,\"System.Title\":\"T\",\"System.State\":\"" + state
        + "\",\"System.Tags\":\"" + tags + "\",\"System.WorkItemType\":\"Bug\"}}]}";

    private static FakeHandler Handler(string batch, string commentsJson = "{\"comments\":[]}") => new FakeHandler()
        .On(HttpMethod.Post, $"{Ado.Org}/Shop/_apis/wit/workitemsbatch", batch)
        .On(HttpMethod.Patch, ItemUrl, "{\"id\":42,\"rev\":6}")
        .On(HttpMethod.Get, CommentsUrl, commentsJson)
        .On(HttpMethod.Post, CommentsUrl, "{\"id\":9,\"text\":\"x\"}");

    private static AzureDevOpsWriteBackConnector Connector(FakeHandler handler) =>
        new(new AzureDevOpsWriteback(Ado.Client(handler), new AzureDevOpsSettings { OrganizationUrl = new Uri(Ado.Org), Project = Ado.Project }));

    private static bool IsCommentPost(RecordedRequest r) =>
        r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/comments", StringComparison.Ordinal);

    private static string PostedComment(FakeHandler handler) =>
        JsonDocument.Parse(handler.Requests.Single(IsCommentPost).Body).RootElement.GetProperty("text").GetString()!;

    [Fact]
    public async Task One_event_posts_one_comment_adds_the_tag_and_sets_the_state()
    {
        var handler = Handler(Batch());

        var said = await Connector(handler).ApplyAsync(
            new TrackerWriteBackAction("42", Key, "pull-request", "Pull request: https://example.com/pr/9.\nA <person> merges it.", "has-pr", "Active"), default);

        var comment = PostedComment(handler);
        Assert.Contains("Written by Autopilot", comment, StringComparison.Ordinal);
        Assert.Contains("<a href=\"https://example.com/pr/9\">https://example.com/pr/9</a>.", comment, StringComparison.Ordinal);
        Assert.Contains("A &lt;person&gt; merges it.", comment, StringComparison.Ordinal);
        Assert.Contains("ref:event:0123456789abcdef<", comment, StringComparison.Ordinal);
        var patches = handler.Requests.Where(r => r.Method == HttpMethod.Patch).Select(r => r.Body).ToList();
        Assert.Equal(2, patches.Count);
        Assert.Contains("autopilot; has-pr", patches[0], StringComparison.Ordinal);
        Assert.Contains("\"Active\"", patches[1], StringComparison.Ordinal);
        Assert.Equal(["event comment", "tag \"has-pr\"", "state to \"Active\""], said);
    }

    [Fact]
    public async Task An_unsigned_comment_has_no_tool_marker_and_is_still_found_again_by_its_reference()
    {
        var first = Handler(Batch());
        var action = new TrackerWriteBackAction("42", Key, "released", "What was done:\n\nFixed it.", null, "Resolved", null, Signed: false);

        await Connector(first).ApplyAsync(action, default);

        var comment = PostedComment(first);
        Assert.DoesNotContain("Autopilot", comment, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Fixed it.", comment, StringComparison.Ordinal);
        Assert.Contains("ref:event:0123456789abcdef<", comment, StringComparison.Ordinal);
        var second = Handler(Batch("Resolved"), JsonSerializer.Serialize(new { comments = new[] { new { id = 9, text = comment } } }));
        var said = await Connector(second).ApplyAsync(action, default);
        Assert.DoesNotContain(second.Requests, r => r.Method == HttpMethod.Patch || IsCommentPost(r));
        Assert.Equal("event comment already posted", said[0]);
    }

    [Fact]
    public async Task Applying_the_same_event_again_changes_nothing()
    {
        var first = Handler(Batch());
        var action = new TrackerWriteBackAction("42", Key, "started", "Autopilot started.", "running", "Active");
        await Connector(first).ApplyAsync(action, default);

        // The item now looks as the first call left it, as after a crash between the write and its record.
        var second = Handler(Batch("Active", "autopilot; running"),
            JsonSerializer.Serialize(new { comments = new[] { new { id = 9, text = PostedComment(first) } } }));
        var said = await Connector(second).ApplyAsync(action, default);

        Assert.DoesNotContain(second.Requests, r => r.Method == HttpMethod.Patch || IsCommentPost(r));
        Assert.Equal(["event comment already posted", "tag \"running\" already set", "state already \"Active\""], said);
    }

    [Fact]
    public async Task A_finished_item_keeps_its_state()
    {
        var handler = Handler(Batch("Closed"));

        var said = await Connector(handler).ApplyAsync(new TrackerWriteBackAction("42", Key, "started", null, null, "Active"), default);

        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Patch);
        Assert.Contains("finished", Assert.Single(said), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_item_in_the_done_state_is_not_moved_back_to_the_started_state()
    {
        var handler = Handler(Batch("Resolved"));

        var said = await Connector(handler).ApplyAsync(
            new TrackerWriteBackAction("42", Key, "started", null, null, "Active", null, ["Resolved"]), default);

        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Patch);
        Assert.Contains("is past \"Active\"", Assert.Single(said), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_item_not_yet_in_the_done_state_moves_to_the_started_state()
    {
        var handler = Handler(Batch("New"));

        var said = await Connector(handler).ApplyAsync(
            new TrackerWriteBackAction("42", Key, "started", null, null, "Active", null, ["Resolved"]), default);

        Assert.Single(handler.Requests, r => r.Method == HttpMethod.Patch);
        Assert.Equal(["state to \"Active\""], said);
    }

    [Fact]
    public async Task An_external_id_that_is_not_a_work_item_number_is_refused_before_any_request()
    {
        var handler = Handler(Batch());

        var ex = await Assert.ThrowsAsync<AzureDevOpsException>(() =>
            Connector(handler).ApplyAsync(new TrackerWriteBackAction("github:acme/widgets#4", Key, "started", "x", null, null), default));

        Assert.Contains("not an Azure DevOps work item number", ex.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
    }
}
