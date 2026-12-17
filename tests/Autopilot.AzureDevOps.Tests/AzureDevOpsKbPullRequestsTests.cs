using Autopilot.Core.Knowledge;

namespace Autopilot.AzureDevOps.Tests;

/// <summary>The Azure DevOps publisher of the knowledge base pull request: a draft one is opened, an open one gets the new text.</summary>
public sealed class AzureDevOpsKbPullRequestsTests
{
    private sealed class Fake(bool created, string? status = "active") : IAzureDevOpsPullRequests
    {
        public Task<string?> GetStatusAsync(int pullRequestId, CancellationToken ct) => Task.FromResult(status);

        public List<string> Calls { get; } = [];

        public Task<DraftPullRequestResult> EnsureDraftAsync(DraftPullRequestRequest request, CancellationToken ct)
        {
            Calls.Add($"ensure {request.SourceBranch} -> {request.TargetBranch}");
            return Task.FromResult(new DraftPullRequestResult(9, "https://dev.azure.com/o/p/_git/r/pullrequest/9", created, true));
        }

        public Task<DraftPullRequestResult> UpdateDescriptionAsync(int pullRequestId, string description, string? title, CancellationToken ct)
        {
            Calls.Add($"update {pullRequestId} {title}");
            return Task.FromResult(new DraftPullRequestResult(pullRequestId, "https://dev.azure.com/o/p/_git/r/pullrequest/9", false, true));
        }

        public Task<bool> PostThreadAsync(int pullRequestId, string text, string key, CancellationToken ct)
        {
            Calls.Add($"thread {pullRequestId}");
            return Task.FromResult(true);
        }

        public Task<bool> PostLineThreadAsync(int pullRequestId, string filePath, int line, string side, string text, string key, CancellationToken ct)
        {
            Calls.Add($"line {pullRequestId} {filePath}:{line}");
            return Task.FromResult(true);
        }
    }

    private static readonly KbPullRequestRequest Request = new("kb/updates", "main", "Knowledge base updates", "Changed files:");

    [Fact]
    public async Task A_new_pull_request_is_opened_as_a_draft_and_not_updated()
    {
        var fake = new Fake(created: true);

        var pr = await new AzureDevOpsKbPullRequests(fake).EnsureDraftAsync(Request, CancellationToken.None);

        Assert.Equal(new KbPullRequest(9, "https://dev.azure.com/o/p/_git/r/pullrequest/9", true), pr);
        Assert.Equal(["ensure kb/updates -> main"], fake.Calls);
    }

    [Fact]
    public async Task An_open_pull_request_gets_the_new_title_and_description()
    {
        var fake = new Fake(created: false);

        var pr = await new AzureDevOpsKbPullRequests(fake).EnsureDraftAsync(Request, CancellationToken.None);

        Assert.False(pr.Created);
        Assert.Equal(["ensure kb/updates -> main", "update 9 Knowledge base updates"], fake.Calls);
    }

    [Theory]
    [InlineData("active", true)]
    [InlineData("completed", false)]
    [InlineData("abandoned", false)]
    public async Task Only_an_active_pull_request_is_open(string status, bool open)
    {
        Assert.Equal(open, await new AzureDevOpsKbPullRequests(new Fake(created: false, status)).IsOpenAsync(9, CancellationToken.None));
    }
}
