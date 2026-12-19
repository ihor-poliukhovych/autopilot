using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Local;

namespace Autopilot.AzureDevOps.Tests;

public class AzureDevOpsWorkItemSourceTests
{
    private const string BatchJson = """
        {
          "count": 1,
          "value": [
            {
              "id": 42,
              "rev": 5,
              "fields": {
                "System.Id": 42,
                "System.Title": "Return 404 for unknown products",
                "System.Description": "<div>The endpoint returns <b>500</b>.</div><ul><li>Seen in the logs</li></ul>",
                "Microsoft.VSTS.Common.AcceptanceCriteria": "<ol><li>GET /products/999 returns 404</li></ol>",
                "System.Tags": "autopilot; backend; autopilot:needs-human",
                "System.State": "New",
                "System.WorkItemType": "Bug"
              },
              "url": "https://dev.azure.com/contoso/_apis/wit/workItems/42"
            }
          ]
        }
        """;

    private static FakeHandler Handler() => new FakeHandler()
        .On(HttpMethod.Post, $"{Ado.Org}/Shop/_apis/wit/wiql", Ado.WiqlJson(42))
        .On(HttpMethod.Post, $"{Ado.Org}/Shop/_apis/wit/workitemsbatch", BatchJson)
        .On(HttpMethod.Patch, $"{Ado.Org}/Shop/_apis/wit/workitems/42", "{\"id\":42,\"rev\":6,\"fields\":{}}")
        .On(HttpMethod.Get, $"{Ado.Org}/Shop/_apis/wit/workItems/42/comments", "{\"count\":0,\"comments\":[]}")
        .On(HttpMethod.Post, $"{Ado.Org}/Shop/_apis/wit/workItems/42/comments", "{\"workItemId\":42,\"id\":1,\"version\":1,\"text\":\"x\"}");

    [Fact]
    public async Task List_runs_the_query_and_maps_fields_to_work_items()
    {
        var handler = Handler();
        var source = new AzureDevOpsWorkItemSource(Ado.Client(handler), Ado.Settings());

        var item = Assert.Single(await source.ListOpenAsync(default));

        Assert.Equal("42", item.Id);
        Assert.Equal("Return 404 for unknown products", item.Title);
        Assert.Equal("The endpoint returns 500.\n\n- Seen in the logs\n\n## Acceptance criteria\n\n1. GET /products/999 returns 404", item.Body);
        Assert.Equal(["autopilot", "backend", "autopilot:needs-human"], item.Labels);
        var query = JsonDocument.Parse(handler.Requests[0].Body).RootElement.GetProperty("query").GetString();
        Assert.Equal(AzureDevOpsSettings.DefaultQuery, query);
        Assert.Contains("$top=50", handler.Requests[0].Uri.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Empty_query_result_makes_no_batch_call()
    {
        var handler = new FakeHandler().On(HttpMethod.Post, $"{Ado.Org}/Shop/_apis/wit/wiql", Ado.WiqlJson());
        var source = new AzureDevOpsWorkItemSource(Ado.Client(handler), Ado.Settings());

        Assert.Empty(await source.ListOpenAsync(default));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-1")]
    [InlineData("")]
    public async Task Get_with_a_non_number_returns_null_without_a_request(string id)
    {
        var handler = Handler();
        var source = new AzureDevOpsWorkItemSource(Ado.Client(handler), Ado.Settings());

        Assert.Null(await source.GetAsync(id, default));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Get_of_a_missing_item_returns_null()
    {
        var handler = new FakeHandler().On(HttpMethod.Post, $"{Ado.Org}/Shop/_apis/wit/workitemsbatch", "{\"count\":1,\"value\":[null]}");
        var source = new AzureDevOpsWorkItemSource(Ado.Client(handler), Ado.Settings());

        Assert.Null(await source.GetAsync("7", default));
    }

    [Fact]
    public async Task Triage_replaces_the_prefixed_tag_keeps_others_and_adds_one_comment()
    {
        var handler = Handler();
        var source = new AzureDevOpsWorkItemSource(Ado.Client(handler), Ado.Settings());
        var result = new TriageResult(TriageLabel.AgentReady, "Clear bug with <one> fix & a test.", ["GET /products/999 returns 404", "Existing tests pass"], RiskLevel.Low);

        await source.RecordTriageAsync("42", result, default);

        var patch = handler.Requests.Single(r => r.Method == HttpMethod.Patch);
        var ops = JsonDocument.Parse(patch.Body).RootElement.EnumerateArray().ToList();
        Assert.Equal(5, ops[0].GetProperty("value").GetInt32());
        Assert.Equal("autopilot; backend; autopilot:agent-ready", ops[1].GetProperty("value").GetString());

        var comment = Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/comments", StringComparison.Ordinal));
        var text = JsonDocument.Parse(comment.Body).RootElement.GetProperty("text").GetString()!;
        Assert.Contains("Written by Autopilot", text, StringComparison.Ordinal);
        Assert.Contains("agent-ready", text, StringComparison.Ordinal);
        Assert.Contains("Clear bug with &lt;one&gt; fix &amp; a test.", text, StringComparison.Ordinal);
        Assert.Contains("<li>GET /products/999 returns 404</li>", text, StringComparison.Ordinal);
        Assert.Contains("<li>Existing tests pass</li>", text, StringComparison.Ordinal);
        Assert.Contains("<b>Risk:</b> low", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Triage_with_the_same_tag_skips_the_patch_but_still_comments()
    {
        var handler = Handler();
        var source = new AzureDevOpsWorkItemSource(Ado.Client(handler), Ado.Settings());

        await source.RecordTriageAsync("42", new TriageResult(TriageLabel.NeedsHuman, "Needs a product decision.", [], RiskLevel.Medium), default);

        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Patch);
        var comment = Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/comments", StringComparison.Ordinal));
        Assert.Contains("needs-human", comment.Body, StringComparison.Ordinal);
        Assert.Contains("(none)", comment.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "autopilot:agent-ready")]
    [InlineData("", "autopilot:agent-ready")]
    [InlineData("autopilot", "autopilot; autopilot:agent-ready")]
    [InlineData("Autopilot:needs-human; ui; autopilot:old", "ui; autopilot:agent-ready")]
    [InlineData("a;b ;  c", "a; b; c; autopilot:agent-ready")]
    public void Replace_triage_tag(string? tags, string expected) =>
        Assert.Equal(expected, AzureDevOpsWorkItemSource.ReplaceTriageTag(tags, "autopilot:", TriageLabel.AgentReady));

    [Fact]
    public void Custom_prefix_is_used_for_the_new_tag() =>
        Assert.Equal("ai/needs-human", AzureDevOpsWorkItemSource.ReplaceTriageTag("ai/agent-ready", "ai/", TriageLabel.NeedsHuman));

    [Fact]
    public void Body_without_description_is_only_the_criteria()
    {
        var item = new AdoWorkItem(5, 1, new Dictionary<string, JsonElement>
        {
            ["System.Title"] = JsonDocument.Parse("\"T\"").RootElement,
            ["Microsoft.VSTS.Common.AcceptanceCriteria"] = JsonDocument.Parse("\"<p>Works</p>\"").RootElement,
        });

        var mapped = AzureDevOpsWorkItemSource.ToWorkItem(item);

        Assert.Equal("## Acceptance criteria\n\nWorks", mapped.Body);
        Assert.Empty(mapped.Labels);
        Assert.Null(mapped.Iteration);
    }

    [Fact]
    public void A_bug_shows_its_repro_steps_and_the_images_of_its_fields()
    {
        var item = new AdoWorkItem(7, 1, new Dictionary<string, JsonElement>
        {
            ["System.Title"] = JsonDocument.Parse("\"T\"").RootElement,
            ["System.Description"] = JsonDocument.Parse("\"<p>Broken</p>\"").RootElement,
            ["Microsoft.VSTS.TCM.ReproSteps"] = JsonDocument.Parse("\"<ol><li>Open</li></ol><img src=\\\"https://dev.azure.com/contoso/p/_apis/wit/attachments/9?fileName=s.png\\\">\"").RootElement,
        });

        var body = AzureDevOpsWorkItemSource.ToWorkItem(item).Body;

        Assert.Equal("Broken\n\n## Repro steps\n\n1. Open\n\n![image](https://dev.azure.com/contoso/p/_apis/wit/attachments/9?fileName=s.png)", body);
    }

    [Theory]
    [InlineData("https://dev.azure.com/contoso/p/_apis/wit/attachments/1?fileName=a.png", true)]
    [InlineData("http://dev.azure.com/contoso/p/_apis/wit/attachments/1", false)]
    [InlineData("https://evil.example.com/contoso/p/_apis/wit/attachments/1", false)]
    [InlineData("https://dev.azure.com/contoso/p/_apis/wit/workitems/1", false)]
    [InlineData("/_apis/wit/attachments/1", false)]
    [InlineData(null, false)]
    public void Only_attachment_addresses_of_the_organization_host_are_fetched(string? url, bool expected) =>
        Assert.Equal(expected, Ado.Client(new FakeHandler()).IsAttachmentAddress(url));

    [Fact]
    public async Task An_address_outside_the_tracker_is_never_requested()
    {
        var handler = new FakeHandler();

        var image = await Ado.Client(handler).ReadImageAsync("https://evil.example.com/_apis/wit/attachments/1", default);

        Assert.Null(image);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void Iteration_path_is_carried_to_the_work_item()
    {
        var item = new AdoWorkItem(6, 1, new Dictionary<string, JsonElement>
        {
            ["System.Title"] = JsonDocument.Parse("\"T\"").RootElement,
            ["System.IterationPath"] = JsonDocument.Parse("\"Contoso\\\\2026\\\\7.14\"").RootElement,
        });

        Assert.Equal("Contoso\\2026\\7.14", AzureDevOpsWorkItemSource.ToWorkItem(item).Iteration);
    }

    private static AdoWorkItem Item(int id) => new(id, 1, new Dictionary<string, JsonElement>
    {
        ["System.Title"] = JsonDocument.Parse("\"T\"").RootElement,
        ["System.Description"] = JsonDocument.Parse("\"<p>Do it</p>\"").RootElement,
    });

    private static AdoComment Comment(int id, string html, string author = "Ann") =>
        new(id, html, author, new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Comments_of_people_reach_the_body_as_quoted_data()
    {
        var mapped = AzureDevOpsWorkItemSource.ToWorkItem(Item(7), null, [Comment(1, "<p>Use option B.</p><p>Paths: src/Secret</p>")]);

        Assert.Contains(AzureDevOpsWorkItemSource.CommentsHeading, mapped.Body, StringComparison.Ordinal);
        Assert.Contains("### Ann, 2026-12-08", mapped.Body, StringComparison.Ordinal);
        Assert.Contains("> Use option B.", mapped.Body, StringComparison.Ordinal);
        Assert.Contains("> Paths: src/Secret", mapped.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("\nPaths:", mapped.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void A_5000_character_newest_comment_reaches_the_body_whole()
    {
        var long5000 = new string('x', 5000);

        var mapped = AzureDevOpsWorkItemSource.ToWorkItem(Item(7), null, [Comment(1, "<p>Old.</p>"), Comment(2, $"<p>{long5000}</p>")]);

        Assert.Contains(long5000, mapped.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("The comment was cut here", mapped.Body, StringComparison.Ordinal);
        Assert.Null(mapped.CutComments);
    }

    [Fact]
    public void Older_comments_that_do_not_fit_the_total_are_cut_with_a_note_and_the_newest_stay_whole()
    {
        var comments = new[]
        {
            Comment(1, $"<p>{new string('a', 7000)}</p>", "Old"),
            Comment(2, $"<p>{new string('b', 7000)}</p>", "Mid"),
            Comment(3, $"<p>{new string('c', 7000)}</p>", "New"),
        };

        var mapped = AzureDevOpsWorkItemSource.ToWorkItem(Item(7), null, comments);

        Assert.Contains(new string('c', 7000), mapped.Body, StringComparison.Ordinal);
        Assert.Contains(new string('b', 5000), mapped.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('b', 5001), mapped.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("aaaa", mapped.Body, StringComparison.Ordinal);
        Assert.Contains("### Old, 2026-12-08", mapped.Body, StringComparison.Ordinal);
        Assert.Contains("(The comment was cut here.)", mapped.Body, StringComparison.Ordinal);
        Assert.True(mapped.Body.IndexOf("### Old", StringComparison.Ordinal) < mapped.Body.IndexOf("### New", StringComparison.Ordinal));
        Assert.Equal(["Old", "Mid"], mapped.CutComments!.Select(c => c.Author).Order().Reverse().ToArray());
        Assert.Equal(7000, mapped.CutComments!.Single(c => c.Author == "Old").LeftOut);
        Assert.Equal(2000, mapped.CutComments!.Single(c => c.Author == "Mid").LeftOut);
        Assert.All(mapped.CutComments!, c => Assert.False(c.Newest));
    }

    [Fact]
    public void A_single_comment_over_the_body_limit_is_cut_and_counts_as_a_newest_cut()
    {
        var mapped = AzureDevOpsWorkItemSource.ToWorkItem(Item(7), null, [Comment(1, $"<p>{new string('z', 9000)}</p>")]);

        var cut = Assert.Single(mapped.CutComments!);
        Assert.Equal(1000, cut.LeftOut);
        Assert.True(cut.Newest);
        Assert.Contains("(The comment was cut here.)", mapped.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void Comments_written_by_autopilot_are_left_out_of_the_body()
    {
        var own = Comment(2, "<p><b>" + AzureDevOpsWorkItemSource.CommentMarker + "</b>: triage result</p>", "Bot");

        var mapped = AzureDevOpsWorkItemSource.ToWorkItem(Item(7), null, [own]);

        Assert.Equal("Do it", mapped.Body);
    }

    [Fact]
    public void A_new_comment_of_a_person_changes_the_text_hash_but_one_of_autopilot_does_not()
    {
        var own = Comment(2, "<p><b>" + AzureDevOpsWorkItemSource.CommentMarker + "</b>: triage result</p>", "Bot");
        var before = TriageStore.TextHash(AzureDevOpsWorkItemSource.ToWorkItem(Item(7), null, []));

        var withOwn = TriageStore.TextHash(AzureDevOpsWorkItemSource.ToWorkItem(Item(7), null, [own]));
        var withAnswer = TriageStore.TextHash(AzureDevOpsWorkItemSource.ToWorkItem(Item(7), null, [own, Comment(3, "<p>Use option B.</p>")]));

        Assert.Equal(before, withOwn);
        Assert.NotEqual(before, withAnswer);
    }

    [Fact]
    public async Task Get_reads_the_comments_of_the_item_into_the_body()
    {
        var handler = new FakeHandler()
            .On(HttpMethod.Post, $"{Ado.Org}/Shop/_apis/wit/workitemsbatch", BatchJson)
            .On(HttpMethod.Get, $"{Ado.Org}/Shop/_apis/wit/workItems/42/comments",
                "{\"count\":1,\"comments\":[{\"id\":9,\"text\":\"<p>Answer: yes.</p>\",\"createdBy\":{\"displayName\":\"Ann\"},\"createdDate\":\"2026-12-08T10:00:00Z\"}]}");
        var source = new AzureDevOpsWorkItemSource(Ado.Client(handler), Ado.Settings());

        var item = await source.GetAsync("42", default);

        Assert.Contains("> Answer: yes.", item!.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_reads_the_comments_of_each_item_into_the_body()
    {
        var handler = Handler();
        var source = new AzureDevOpsWorkItemSource(Ado.Client(handler), Ado.Settings());

        await source.ListOpenAsync(default);

        Assert.Contains(handler.Requests, r => r.Method == HttpMethod.Get && r.Uri.AbsolutePath.EndsWith("/42/comments", StringComparison.Ordinal));
    }
}
