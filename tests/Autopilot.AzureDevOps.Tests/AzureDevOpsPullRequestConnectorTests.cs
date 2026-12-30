using System.Text.Json;
using Autopilot.Core.PullRequests;

namespace Autopilot.AzureDevOps.Tests;

/// <summary>
/// The tracker-neutral pull request connector on Azure DevOps (ADR 0206): it opens or reuses a draft and posts a review
/// as threads, through a fake <see cref="IAzureDevOpsPullRequests"/> or a fake HTTP handler. Nothing reaches the network.
/// </summary>
public sealed class AzureDevOpsPullRequestConnectorTests
{
    private sealed class Fake(bool created = true, ISet<string>? posted = null) : IAzureDevOpsPullRequests
    {
        private readonly ISet<string> _posted = posted ?? new HashSet<string>();

        public List<string> Calls { get; } = [];

        public DraftPullRequestRequest? Draft { get; private set; }

        public Task<string?> GetStatusAsync(int pullRequestId, CancellationToken ct) => Task.FromResult<string?>("active");

        public Task<DraftPullRequestResult> EnsureDraftAsync(DraftPullRequestRequest request, CancellationToken ct)
        {
            Draft = request;
            Calls.Add("ensure");
            return Task.FromResult(new DraftPullRequestResult(9, "https://dev.azure.com/o/p/_git/r/pullrequest/9", created, true));
        }

        public Task<DraftPullRequestResult> UpdateDescriptionAsync(int pullRequestId, string description, string? title, CancellationToken ct) =>
            throw new InvalidOperationException("The connector never updates a description.");

        public Task<bool> PostThreadAsync(int pullRequestId, string text, string key, CancellationToken ct)
        {
            Calls.Add($"thread {pullRequestId} {key} {text}");
            return Task.FromResult(_posted.Add(key));
        }

        public Task<bool> PostLineThreadAsync(int pullRequestId, string filePath, int line, string side, string text, string key, CancellationToken ct)
        {
            Calls.Add($"line {pullRequestId} {filePath}:{line} {side} {key}");
            return Task.FromResult(_posted.Add(key));
        }
    }

    private static readonly PullRequestReview Review = PullRequestReview.Parse(22, """
        {"summary": "Two things.", "comments": [
          {"file": "src/A.cs", "line": 12, "text": "Use a constant."},
          {"file": "src/B.cs", "line": 3, "text": "Check for null."}]}
        """);

    [Fact]
    public async Task A_secret_in_a_draft_or_a_review_is_refused_before_a_request_and_a_formatted_finding_is_not()
    {
        var secret = "ghp_" + new string('c', 36);
        var fake = new Fake();
        var connector = new AzureDevOpsPullRequestConnector(fake);

        // The real pull request class and client: the fake handler sees no request at all.
        var handler = new FakeHandler();
        var real = new AzureDevOpsPullRequests(Ado.Client(handler), Ado.Settings());
        await Assert.ThrowsAsync<PublishedTextRefusedException>(() =>
            new AzureDevOpsPullRequestConnector(real).OpenDraftAsync(new PullRequestDraft("feat/x", "main", "T", $"log {secret}"), CancellationToken.None));
        await Assert.ThrowsAsync<PublishedTextRefusedException>(() => real.PostThreadAsync(1, $"x {secret}", "k", CancellationToken.None));
        await Assert.ThrowsAsync<PublishedTextRefusedException>(() => real.PostLineThreadAsync(1, "src/A.cs", 3, "new", $"x {secret}", "k", CancellationToken.None));
        await Assert.ThrowsAsync<PublishedTextRefusedException>(() => real.UpdateDescriptionAsync(1, $"x {secret}", null, CancellationToken.None));
        Assert.Empty(handler.Requests);

        var finding = PullRequestReview.Parse(5, """{"summary": "ok", "comments": [{"file": "src/Auth/TokenService.cs", "line": 42, "text": "src/Auth/TokenService.cs:42: some finding, cancellationToken: ct, [REDACTED:token]"}]}""");
        await connector.PostReviewAsync(finding, CancellationToken.None);
        Assert.Contains(fake.Calls, c => c.StartsWith("line 5 src/Auth/TokenService.cs:42", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("42", 42)]
    [InlineData(null, null)]
    [InlineData("github:o/r#4", null)]
    [InlineData("0", null)]
    public async Task A_draft_is_opened_with_the_work_item_linked_when_the_external_id_is_one(string? externalId, int? workItem)
    {
        var fake = new Fake(created: false);

        var opened = await new AzureDevOpsPullRequestConnector(fake).OpenDraftAsync(
            new PullRequestDraft("feat/x", "main", "Title", "Body", externalId), CancellationToken.None);

        Assert.Equal(new OpenedPullRequest(9, "https://dev.azure.com/o/p/_git/r/pullrequest/9", false), opened);
        Assert.Equal(new DraftPullRequestRequest("feat/x", "main", "Title", "Body", workItem), fake.Draft);
    }

    [Fact]
    public async Task A_review_is_a_summary_thread_and_one_line_thread_per_finding_and_a_repeat_posts_nothing()
    {
        var posted = new HashSet<string>();
        var first = new Fake(posted: posted);
        var connector = new AzureDevOpsPullRequestConnector(first);

        var said = await connector.PostReviewAsync(Review, CancellationToken.None);

        Assert.Equal(["review summary added", "2 of 2 finding(s) added"], said);
        Assert.Equal(
        [
            $"thread 22 review:{Review.Key} Two things.",
            $"line 22 src/A.cs:12 new review:{Review.Key}:0",
            $"line 22 src/B.cs:3 new review:{Review.Key}:1",
        ], first.Calls);

        var again = await new AzureDevOpsPullRequestConnector(new Fake(posted: posted)).PostReviewAsync(Review, CancellationToken.None);

        Assert.Equal(["review summary already posted", "0 of 2 finding(s) added, the others were already posted"], again);
    }

    [Fact]
    public async Task A_review_without_findings_says_only_the_summary()
    {
        var said = await new AzureDevOpsPullRequestConnector(new Fake()).PostReviewAsync(
            PullRequestReview.Parse(22, """{"summary": "Fine."}"""), CancellationToken.None);

        Assert.Equal(["review summary added"], said);
    }

    private const string ThreadsUrl = Ado.Org + "/Shop/_apis/git/repositories/" + Ado.RepoId + "/pullrequests/22/threads";

    private static AzureDevOpsPullRequests PullRequests(FakeHandler handler) =>
        new(Ado.Client(handler), new AzureDevOpsSettings { OrganizationUrl = new Uri(Ado.Org), Project = Ado.Project, Repository = Ado.Repo });

    [Fact]
    public async Task A_thread_tied_to_no_file_is_encoded_marked_and_posted_once_for_the_same_key()
    {
        var first = new FakeHandler()
            .On(HttpMethod.Get, $"{Ado.Org}/Shop/_apis/git/repositories/{Ado.Repo}", Ado.RepositoryJson)
            .On(HttpMethod.Get, ThreadsUrl, "{\"value\":[]}")
            .On(HttpMethod.Post, ThreadsUrl, "{\"id\":7}");

        var created = await PullRequests(first).PostThreadAsync(22, "Use <b>a</b> constant <!-- autopilot:comment:k1 -->", "k1", default);

        Assert.True(created);
        var post = JsonDocument.Parse(first.Requests.Single(r => r.Method == HttpMethod.Post).Body).RootElement;
        Assert.False(post.TryGetProperty("threadContext", out _));
        var content = post.GetProperty("comments")[0].GetProperty("content").GetString()!;
        Assert.Contains("&lt;b&gt;a&lt;/b&gt;", content, StringComparison.Ordinal);
        Assert.EndsWith("\n\n<!-- autopilot:comment:k1 -->", content, StringComparison.Ordinal);
        Assert.Equal(1, content.Split("<!-- autopilot:comment:k1 -->").Length - 1);

        var existing = JsonSerializer.Serialize(new { value = new[] { new { id = 7, status = "active", comments = new[] { new { id = 1, content } } } } });
        var second = new FakeHandler()
            .On(HttpMethod.Get, $"{Ado.Org}/Shop/_apis/git/repositories/{Ado.Repo}", Ado.RepositoryJson)
            .On(HttpMethod.Get, ThreadsUrl, existing)
            .On(HttpMethod.Post, ThreadsUrl, "{\"id\":8}");

        Assert.False(await PullRequests(second).PostThreadAsync(22, "Again", "k1", default));
        Assert.True(await PullRequests(second).PostThreadAsync(22, "Other", "k2", default));
        Assert.Single(second.Requests, r => r.Method == HttpMethod.Post);
        Assert.DoesNotContain(second.Requests, r => r.Method == HttpMethod.Patch || r.Method == HttpMethod.Put);
    }
}
