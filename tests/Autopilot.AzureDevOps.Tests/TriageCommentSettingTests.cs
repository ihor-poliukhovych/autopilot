using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Sync;

namespace Autopilot.AzureDevOps.Tests;

/// <summary>Task 937 (ADR 0137): the fixed triage comment is kept only for a project without <c>sync.writeBack</c>; the triaged comment has no signature.</summary>
public class TriageCommentSettingTests
{
    private const string CommentsUrl = Ado.Org + "/Shop/_apis/wit/workItems/42/comments";
    private const string Key = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static readonly TriageResult Ready = new(TriageLabel.AgentReady, "Small.", ["It returns 404"], RiskLevel.Low);

    private static FakeHandler Handler(string commentsJson = "{\"comments\":[]}") => new FakeHandler()
        .On(HttpMethod.Post, $"{Ado.Org}/Shop/_apis/wit/workitemsbatch",
            "{\"count\":1,\"value\":[{\"id\":42,\"rev\":5,\"fields\":{\"System.Id\":42,\"System.Title\":\"T\",\"System.State\":\"New\",\"System.Tags\":\"autopilot\",\"System.WorkItemType\":\"Bug\"}}]}")
        .On(HttpMethod.Patch, Ado.Org + "/Shop/_apis/wit/workitems/42", "{\"id\":42,\"rev\":6}")
        .On(HttpMethod.Get, CommentsUrl, commentsJson)
        .On(HttpMethod.Post, CommentsUrl, "{\"id\":9,\"text\":\"x\"}");

    private static bool IsCommentPost(RecordedRequest r) =>
        r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/comments", StringComparison.Ordinal);

    [Fact]
    public async Task A_project_without_sync_write_back_keeps_the_fixed_triage_comment()
    {
        var handler = Handler();
        var source = new AzureDevOpsWorkItemSource(Ado.Client(handler), Ado.Settings());

        await source.RecordTriageAsync("42", Ready, default);

        var text = JsonDocument.Parse(Assert.Single(handler.Requests, IsCommentPost).Body).RootElement.GetProperty("text").GetString()!;
        Assert.Contains("Written by Autopilot", text, StringComparison.Ordinal);
        Assert.Contains("<b>Risk:</b> low", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_project_with_sync_write_back_posts_no_fixed_comment_but_still_sets_the_tag()
    {
        var handler = Handler();
        var source = new AzureDevOpsWorkItemSource(Ado.Client(handler), Ado.Settings() with { LegacyTriageComment = false });

        await source.RecordTriageAsync("42", Ready, default);

        Assert.DoesNotContain(handler.Requests, IsCommentPost);
        Assert.Contains("autopilot:agent-ready", Assert.Single(handler.Requests, r => r.Method == HttpMethod.Patch).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_triaged_comment_is_posted_once_with_no_signature_and_only_the_small_reference_line()
    {
        var action = new TrackerWriteBackAction("42", Key, "triaged", "How we understand the task:\nA <b>.\n\nHow to test:\nTry it", null, null, Signed: false);
        var handler = Handler();
        var connector = new AzureDevOpsWriteBackConnector(new AzureDevOpsWriteback(Ado.Client(handler), Ado.Settings()));
        await connector.ApplyAsync(action, default);

        var posted = JsonDocument.Parse(Assert.Single(handler.Requests, IsCommentPost).Body).RootElement.GetProperty("text").GetString()!;
        Assert.DoesNotContain("Autopilot", posted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("How we understand the task:", posted, StringComparison.Ordinal);
        Assert.Contains("ref:event:0123456789abcdef", posted, StringComparison.Ordinal);

        // The comment is on the item now: a retry posts nothing.
        var again = Handler(JsonSerializer.Serialize(new { comments = new[] { new { id = 9, text = posted } } }));
        await new AzureDevOpsWriteBackConnector(new AzureDevOpsWriteback(Ado.Client(again), Ado.Settings())).ApplyAsync(action, default);
        Assert.DoesNotContain(again.Requests, IsCommentPost);
    }

    [Fact]
    public async Task A_failing_tracker_throws_so_the_write_stays_pending()
    {
        var handler = new FakeHandler().On(HttpMethod.Get, CommentsUrl, "{\"message\":\"no\"}", System.Net.HttpStatusCode.Forbidden);
        var connector = new AzureDevOpsWriteBackConnector(new AzureDevOpsWriteback(Ado.Client(handler), Ado.Settings()));

        await Assert.ThrowsAsync<AzureDevOpsException>(() => connector.ApplyAsync(new TrackerWriteBackAction("42", Key, "triaged", "text", null, null, Signed: false), default));
    }

    [Fact]
    public void A_comment_with_only_the_reference_line_is_still_recognised_as_its_own()
    {
        Assert.True(AzureDevOpsWorkItemSource.IsOwnComment("<p>text</p><p><small>ref:event:0123456789abcdef</small></p>"));
        Assert.True(AzureDevOpsWorkItemSource.IsOwnComment("<p><b>Written by Autopilot</b></p>"));
        Assert.False(AzureDevOpsWorkItemSource.IsOwnComment("<p>Use option B, see ref:event for details.</p>"));
    }
}
