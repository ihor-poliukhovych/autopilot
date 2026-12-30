using Autopilot.Core.Process;
using Autopilot.Core.PullRequests;

namespace Autopilot.Core.Tests.PullRequests;

/// <summary>The review file and the GitHub pull request connector, with a fake gh: no test starts a process.</summary>
public sealed class PullRequestConnectorTests
{
    private const string Review = """
        {"summary": "Two things to fix.", "comments": [
          {"file": "src/A.cs", "line": 12, "text": "Use a constant."},
          {"file": "src/B.cs", "line": 3, "text": "Check for null."}]}
        """;

    private static ProcessResult Ok(string output = "") => new(0, output, string.Empty, output, false, TimeSpan.Zero);

    private static ProcessResult Fail(string error) => new(1, string.Empty, error, error, false, TimeSpan.Zero);

    private static GitHubPullRequestConnector Gh(List<string> calls, Func<IReadOnlyList<string>, ProcessResult> answer) =>
        new("x", (args, _) =>
        {
            calls.Add(string.Join(' ', args));
            return Task.FromResult(answer(args));
        });

    [Fact]
    public void A_review_is_read_with_its_summary_and_findings_and_a_key_from_its_content()
    {
        var review = PullRequestReview.Parse(7, Review);

        Assert.Equal(7, review.Number);
        Assert.Equal("Two things to fix.", review.Summary);
        Assert.Equal([new ReviewLine("src/A.cs", 12, "Use a constant."), new ReviewLine("src/B.cs", 3, "Check for null.")], review.Lines);
        Assert.Matches("^[0-9a-f]{16}$", review.Key);
        Assert.Equal(review.Key, PullRequestReview.Parse(7, Review).Key);
        Assert.NotEqual(review.Key, PullRequestReview.Parse(8, Review).Key);
        Assert.NotEqual(review.Key, PullRequestReview.Parse(7, Review.Replace("Use a constant.", "Use a field.", StringComparison.Ordinal)).Key);
    }

    [Fact]
    public void A_review_with_a_summary_only_has_no_findings()
    {
        var review = PullRequestReview.Parse(1, """{"summary": "  Looks fine.  "}""");

        Assert.Equal("Looks fine.", review.Summary);
        Assert.Empty(review.Lines);
    }

    [Theory]
    [InlineData("not json", "not valid JSON")]
    [InlineData("{}", "\"summary\"")]
    [InlineData("""{"summary": " "}""", "\"summary\"")]
    [InlineData("""{"summary": "s", "comments": [{"file": "a.cs", "line": 0, "text": "t"}]}""", "\"line\" above 0")]
    [InlineData("""{"summary": "s", "comments": [{"file": "", "line": 1, "text": "t"}]}""", "\"file\"")]
    [InlineData("""{"summary": "s", "comments": [{"file": "a.cs", "line": 1}]}""", "\"text\"")]
    [InlineData("""{"summary": "s", "comments": [null]}""", "\"file\"")]
    public void A_text_that_is_not_a_review_is_refused_with_the_reason(string json, string reason)
    {
        var ex = Assert.Throws<FormatException>(() => PullRequestReview.Parse(1, json));

        Assert.Contains(reason, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_review_with_a_real_formatted_finding_is_posted_unchanged_and_one_with_a_secret_or_a_draft_with_one_sends_nothing()
    {
        var calls = new List<string>();
        var gh = Gh(calls, args => args[1] == "view" ? Ok("{}") : args[1] == "list" ? Ok("[]") : Ok("https://github.com/o/r/pull/41\n"));
        var finding = "src/Auth/TokenService.cs:42: the check is missing; cancellationToken: ct is never passed (Password: required)";
        var fine = new PullRequestReview(7, "key1", "Ordinary summary.", [new ReviewLine("src/Auth/TokenService.cs", 42, finding)]);

        await gh.PostReviewAsync(fine, CancellationToken.None);

        Assert.Contains(calls, c => c.Contains(finding, StringComparison.Ordinal));
        calls.Clear();

        var secret = "ghp_" + new string('b', 36);
        var inSummary = new PullRequestReview(7, "key2", $"copied {secret}", []);
        var inLine = new PullRequestReview(7, "key3", "ok", [new ReviewLine("src/A.cs", 1, $"see {secret}")]);
        Assert.Contains("review summary", (await Assert.ThrowsAsync<PublishedTextRefusedException>(() => gh.PostReviewAsync(inSummary, CancellationToken.None))).Message, StringComparison.Ordinal);
        Assert.Contains("review comment", (await Assert.ThrowsAsync<PublishedTextRefusedException>(() => gh.PostReviewAsync(inLine, CancellationToken.None))).Message, StringComparison.Ordinal);
        Assert.Contains("pull request description", (await Assert.ThrowsAsync<PublishedTextRefusedException>(() => gh.OpenDraftAsync(new PullRequestDraft("feat/x", "main", "T", secret), CancellationToken.None))).Message, StringComparison.Ordinal);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Without_an_open_pull_request_a_draft_is_opened_and_its_number_read_from_the_address()
    {
        var calls = new List<string>();
        var gh = Gh(calls, args => args[1] == "list" ? Ok("[]") : Ok("Creating pull request\nhttps://github.com/o/r/pull/41\n"));

        var opened = await gh.OpenDraftAsync(new PullRequestDraft("feat/x", "main", "Title", "Body"), CancellationToken.None);

        Assert.Equal(new OpenedPullRequest(41, "https://github.com/o/r/pull/41", true), opened);
        Assert.Equal("pr list --head feat/x --base main --state open --json number,url", calls[0]);
        Assert.Equal("pr create --draft --base main --head feat/x --title Title --body Body", calls[1]);
    }

    [Fact]
    public async Task An_open_pull_request_from_the_branch_is_reused_and_nothing_is_created()
    {
        var calls = new List<string>();
        var gh = Gh(calls, _ => Ok("[{\"number\":12,\"url\":\"https://github.com/o/r/pull/12\"}]"));

        var opened = await gh.OpenDraftAsync(new PullRequestDraft("feat/x", "main", "Title", "Body"), CancellationToken.None);

        Assert.Equal(new OpenedPullRequest(12, "https://github.com/o/r/pull/12", false), opened);
        Assert.Single(calls);
    }

    [Fact]
    public async Task A_review_is_one_comment_with_the_findings_and_its_reference_line()
    {
        var calls = new List<string>();
        var bodies = new List<string>();
        var gh = new GitHubPullRequestConnector("x", (args, _) =>
        {
            calls.Add(string.Join(' ', args.Take(3)));
            if (args[1] == "comment")
            {
                bodies.Add(args[^1]);
            }

            return Task.FromResult(args[1] == "view" ? Ok("{\"comments\":[{\"body\":\"other\"}]}") : Ok());
        });
        var review = PullRequestReview.Parse(7, Review);

        var said = await gh.PostReviewAsync(review, CancellationToken.None);

        Assert.Equal(["review comment added with 2 finding(s)"], said);
        Assert.Equal(["pr view 7", "pr comment 7"], calls);
        var body = Assert.Single(bodies);
        Assert.StartsWith("**Written by Autopilot**\n\nTwo things to fix.", body, StringComparison.Ordinal);
        Assert.Contains("\n- `src/A.cs:12` Use a constant.", body, StringComparison.Ordinal);
        Assert.EndsWith("\n\nref:review:" + review.Key, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_review_whose_reference_is_already_on_the_pull_request_is_not_posted_again()
    {
        var review = PullRequestReview.Parse(7, Review);
        var calls = new List<string>();
        var gh = Gh(calls, _ => Ok("{\"comments\":[{\"body\":\"text\\n\\nref:review:" + review.Key + "\"}]}"));

        var said = await gh.PostReviewAsync(review, CancellationToken.None);

        Assert.Equal(["review already posted"], said);
        Assert.DoesNotContain(calls, c => c.StartsWith("pr comment", StringComparison.Ordinal));
    }

    [Fact]
    public async Task No_call_marks_ready_approves_or_merges()
    {
        var calls = new List<string>();
        var gh = Gh(calls, args => args[1] switch
        {
            "list" => Ok("[]"),
            "create" => Ok("https://github.com/o/r/pull/5"),
            "view" => Ok("{\"comments\":[]}"),
            _ => Ok(),
        });

        await gh.OpenDraftAsync(new PullRequestDraft("feat/x", "main", "T", "B"), CancellationToken.None);
        await gh.PostReviewAsync(PullRequestReview.Parse(5, Review), CancellationToken.None);

        Assert.All(calls, c => Assert.Matches("^pr (list|create|view|comment) ", c));
    }

    [Fact]
    public async Task A_failing_gh_call_throws_with_what_gh_said()
    {
        var gh = Gh([], _ => Fail("\nnot signed in to github.com\n"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            gh.OpenDraftAsync(new PullRequestDraft("feat/x", "main", "T", "B"), CancellationToken.None));

        Assert.Equal("gh could not list the pull requests: not signed in to github.com", ex.Message);
    }
}
