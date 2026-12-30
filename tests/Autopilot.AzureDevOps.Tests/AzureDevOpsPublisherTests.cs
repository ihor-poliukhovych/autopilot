using System.Net;
using System.Text.Json;
using Autopilot.Core.Gate;

namespace Autopilot.AzureDevOps.Tests;

public class AzureDevOpsPublisherTests
{
    private static FakeHandler Handler(HttpStatusCode prStatus = HttpStatusCode.Created, string? prJson = null) => new FakeHandler()
        .On(HttpMethod.Get, $"{Ado.Org}/Shop/_apis/git/repositories/shop-api", Ado.RepositoryJson)
        .On(HttpMethod.Get, $"{Ado.Org}/Shop/_apis/git/repositories/{Ado.RepoId}/pullrequests", "{\"count\":0,\"value\":[]}")
        .On(HttpMethod.Post, $"{Ado.Org}/Shop/_apis/git/repositories/{Ado.RepoId}/pullrequests", prJson ?? AzureDevOpsClientTests.PullRequestJson, prStatus);

    private static AzureDevOpsPublisher Publisher(FakeHandler handler, RecordingPusher pusher, bool draft = true) =>
        new(Ado.Client(handler), Ado.Settings() with { DraftPullRequests = draft }, "C:/work/shop", "main", "autopilot/", pusher);

    [Fact]
    public void Description_has_the_review_guide_and_keeps_it_when_the_text_is_cut()
    {
        var request = Ado.Request();
        var longBody = new string('x', 10_000);
        request = request with { WorkItem = request.WorkItem with { Body = longBody }, Diff = "diff --git a/src/A.cs b/src/A.cs\n@@ -1 +1 @@\n+a\n" };

        var description = AzureDevOpsPublisher.Cut(AzureDevOpsPublisher.DefaultDescription(request));

        Assert.True(description.Length <= AzureDevOpsPublisher.MaxDescriptionLength);
        Assert.Contains("## Review guide", description);
        Assert.Contains("`src/A.cs`", description);
        Assert.Contains("Cut to fit", description);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pushes_the_branch_then_opens_a_pull_request_that_is_a_draft_as_set(bool draft)
    {
        var handler = Handler();
        var pusher = new RecordingPusher();

        var result = await Publisher(handler, pusher, draft).PublishAsync(Ado.Request(), default);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal($"{Ado.Org}/Shop/_git/shop-api/pullrequest/22", result.Location);
        var push = Assert.Single(pusher.Pushes);
        Assert.Equal(("C:/work/shop", "origin", "autopilot/42"), (push.Path, push.Remote, push.Branch));

        var pr = handler.Requests.Single(r => r.Method == HttpMethod.Post);
        var body = JsonDocument.Parse(pr.Body).RootElement;
        Assert.Equal(draft, body.GetProperty("isDraft").GetBoolean());
        Assert.Equal("refs/heads/autopilot/42", body.GetProperty("sourceRefName").GetString());
        Assert.Equal("refs/heads/main", body.GetProperty("targetRefName").GetString());
        Assert.Equal("[autopilot] Return 404 for unknown products", body.GetProperty("title").GetString());
        Assert.Equal("42", body.GetProperty("workItemRefs")[0].GetProperty("id").GetString());
        Assert.False(body.TryGetProperty("autoCompleteSetBy", out _));
        Assert.False(body.TryGetProperty("completionOptions", out _));

        var description = body.GetProperty("description").GetString()!;
        Assert.Contains("# Return 404 for unknown products", description, StringComparison.Ordinal);
        Assert.Contains("waiting for a person", description, StringComparison.Ordinal);
        Assert.Contains("ProductsTests.Unknown_id_returns_404", description, StringComparison.Ordinal);
        Assert.DoesNotContain("change.patch", description, StringComparison.Ordinal);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Patch || r.Uri.AbsolutePath.Contains("/reviewers", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Publishes_under_the_name_the_pusher_chose_and_keeps_the_title()
    {
        var handler = Handler();
        var pusher = new RecordingPusher { Resolved = "autopilot/42-attempt-1" };

        var result = await Publisher(handler, pusher).PublishAsync(Ado.Request(), default);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("autopilot/42-attempt-1", result.BranchName);
        Assert.Equal("autopilot/42-attempt-1", Assert.Single(pusher.Pushes).Branch);
        var body = JsonDocument.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Post).Body).RootElement;
        Assert.Equal("refs/heads/autopilot/42-attempt-1", body.GetProperty("sourceRefName").GetString());
        Assert.Equal("[autopilot] Return 404 for unknown products", body.GetProperty("title").GetString());
    }

    [Theory]
    [InlineData("main")]
    [InlineData("feature/x")]
    [InlineData("autopilot/")]
    [InlineData("autopilot/42:main")]
    [InlineData("autopilot/../main")]
    [InlineData("autopilot/a b")]
    [InlineData("+autopilot/42")]
    public async Task Refuses_branches_that_are_not_agent_branches(string branch)
    {
        var handler = Handler();
        var pusher = new RecordingPusher();

        var result = await Publisher(handler, pusher).PublishAsync(Ado.Request(branch), default);

        Assert.False(result.Succeeded);
        Assert.Contains("Refusing to push", result.Error, StringComparison.Ordinal);
        Assert.Empty(pusher.Pushes);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task A_secret_in_the_text_is_refused_before_the_push_and_ordinary_text_goes_unchanged()
    {
        var secret = "ghp_" + new string('d', 36);
        var handler = Handler();
        var pusher = new RecordingPusher();
        var request = Ado.Request();

        var refused = await Publisher(handler, pusher).PublishAsync(request with { WorkItem = request.WorkItem with { Body = $"log: {secret}" } }, default);

        Assert.True(refused.Refused);
        Assert.False(refused.Succeeded);
        Assert.Contains("pull request description", refused.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, refused.Error, StringComparison.Ordinal);
        Assert.Empty(pusher.Pushes);
        Assert.Empty(handler.Requests);

        const string ordinary = "src/Auth/TokenService.cs:42: some finding\ncancellationToken: ct\ntoken: [REDACTED:token]\nPassword: **required**\nAuthorization: src/Api/AuthPolicies.cs:12\ntoken: request.Token!\npassword: SHA256-hashed.";
        var ok = await Publisher(handler, pusher).PublishAsync(request with { WorkItem = request.WorkItem with { Body = ordinary } }, default);

        Assert.True(ok.Succeeded, ok.Error);
        var sent = JsonDocument.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Post).Body).RootElement.GetProperty("description").GetString()!;
        Assert.Contains(ordinary, sent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refuses_a_change_the_gate_rejected()
    {
        var handler = Handler();
        var pusher = new RecordingPusher();

        var result = await Publisher(handler, pusher).PublishAsync(Ado.Request(outcome: GateOutcome.Rejected), default);

        Assert.False(result.Succeeded);
        Assert.Empty(pusher.Pushes);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Pull_request_conflict_is_reported_without_the_token()
    {
        var handler = Handler(HttpStatusCode.Conflict, "{\"message\":\"TF401179: An active pull request for the source and target branch already exists.\"}");

        var result = await Publisher(handler, new RecordingPusher()).PublishAsync(Ado.Request(), default);

        Assert.False(result.Succeeded);
        Assert.Contains("TF401179", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(Ado.Token, result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Push_failure_stops_before_the_pull_request()
    {
        var handler = Handler();
        var pusher = new RecordingPusher { Throw = new AzureDevOpsPublishException("git push failed") };

        var result = await Publisher(handler, pusher).PublishAsync(Ado.Request(), default);

        Assert.False(result.Succeeded);
        Assert.Equal("git push failed", result.Error);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public void Long_descriptions_are_cut_with_a_note()
    {
        var cut = AzureDevOpsPublisher.Cut(new string('x', 10_000));

        Assert.Equal(AzureDevOpsPublisher.MaxDescriptionLength, cut.Length);
        Assert.EndsWith("local run folder.)", cut, StringComparison.Ordinal);
    }

    [Fact]
    public void Title_is_one_line_with_the_prefix() =>
        Assert.Equal("[autopilot] Fix the cart total", AzureDevOpsPublisher.Title("Fix the\r\ncart total"));

    [Fact]
    public void Publisher_needs_a_repository() =>
        Assert.Throws<AzureDevOpsSettingsException>(() =>
            new AzureDevOpsPublisher(Ado.Client(new FakeHandler()), Ado.Settings(repository: null), "C:/work", "main", "autopilot/"));
}
