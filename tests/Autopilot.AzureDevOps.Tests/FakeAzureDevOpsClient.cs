namespace Autopilot.AzureDevOps.Tests;

/// <summary>One call the fake client received: the method name and its arguments (without the cancellation token).</summary>
public sealed record FakeCall(string Method, IReadOnlyList<object?> Arguments);

/// <summary>
/// An <see cref="IAzureDevOpsClient"/> that touches no network. It records every call and returns the
/// configured result; a result that was not configured makes the call throw.
/// </summary>
public sealed class FakeAzureDevOpsClient : IAzureDevOpsClient
{
    public List<FakeCall> Calls { get; } = [];

    public AdoWorkItemChange? CreateWorkItemResult { get; set; }

    public AdoWorkItemChange? LinkWorkItemResult { get; set; }

    public IReadOnlyList<AdoWorkItem> WorkItems { get; set; } = [];

    public IReadOnlyList<int> QueryResult { get; set; } = [];

    public AdoPullRequest? PullRequest { get; set; }

    public IReadOnlyList<AdoPullRequest> PullRequests { get; set; } = [];

    public AdoPullRequest? CreatedPullRequest { get; set; }

    public AdoPullRequestChange? PullRequestChange { get; set; }

    public IReadOnlyList<AdoThread> Threads { get; set; } = [];

    public IReadOnlyList<AdoBranch> Branches { get; set; } = [];

    public AdoBranchChange? BranchChange { get; set; }

    public AdoBranchComparison? Comparison { get; set; }

    public AdoRepository? Repository { get; set; }

    public AdoProject? ProjectResult { get; set; }

    public Task<AdoWorkItemChange> CreateWorkItemAsync(WorkItemCreate request, CancellationToken ct) =>
        Answer(nameof(CreateWorkItemAsync), CreateWorkItemResult, request);

    public Task<AdoWorkItemChange> LinkWorkItemToPullRequestAsync(
        int workItemId, string projectId, string repositoryId, int pullRequestId, CancellationToken ct) =>
        Answer(nameof(LinkWorkItemToPullRequestAsync), LinkWorkItemResult, workItemId, projectId, repositoryId, pullRequestId);

    /// <summary>The revision <see cref="UpdateWorkItemAsync"/> returns.</summary>
    public int UpdateWorkItemResult { get; set; } = 1;

    public Task<int> UpdateWorkItemAsync(
        int workItemId, int? expectedRev, IReadOnlyList<WorkItemPatchOp> ops, bool validateOnly, CancellationToken ct) =>
        Answer<int>(nameof(UpdateWorkItemAsync), UpdateWorkItemResult, workItemId, expectedRev, ops, validateOnly);

    public Task AddCommentAsync(int workItemId, string htmlText, CancellationToken ct)
    {
        Calls.Add(new FakeCall(nameof(AddCommentAsync), [workItemId, htmlText]));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<AdoWorkItem>> GetWorkItemsAsync(IReadOnlyList<int> ids, CancellationToken ct) =>
        Answer(nameof(GetWorkItemsAsync), WorkItems, ids);

    public Task<IReadOnlyList<int>> QueryWorkItemIdsAsync(string wiql, int top, CancellationToken ct) =>
        Answer(nameof(QueryWorkItemIdsAsync), QueryResult, wiql, top);

    public Task<AdoPullRequest> GetPullRequestAsync(string repositoryId, int pullRequestId, CancellationToken ct) =>
        Answer(nameof(GetPullRequestAsync), PullRequest, repositoryId, pullRequestId);

    public Task<IReadOnlyList<AdoPullRequest>> ListPullRequestsAsync(string repositoryId, PullRequestQuery query, CancellationToken ct) =>
        Answer(nameof(ListPullRequestsAsync), PullRequests, repositoryId, query);

    public Task<AdoPullRequest> CreateDraftPullRequestAsync(string repositoryId, PullRequestCreate request, CancellationToken ct) =>
        Answer(nameof(CreateDraftPullRequestAsync), CreatedPullRequest, repositoryId, request);

    public Task<AdoPullRequestChange> UpdatePullRequestTargetBranchAsync(string repositoryId, int pullRequestId, string targetBranch, CancellationToken ct) =>
        Answer(nameof(UpdatePullRequestTargetBranchAsync), PullRequestChange, repositoryId, pullRequestId, targetBranch);

    public Task<AdoPullRequestChange> SetPullRequestDraftAsync(string repositoryId, int pullRequestId, bool isDraft, CancellationToken ct) =>
        Answer(nameof(SetPullRequestDraftAsync), PullRequestChange, repositoryId, pullRequestId, isDraft);

    public Task<AdoPullRequestChange> AbandonPullRequestAsync(string repositoryId, int pullRequestId, CancellationToken ct) =>
        Answer(nameof(AbandonPullRequestAsync), PullRequestChange, repositoryId, pullRequestId);

    public Task<IReadOnlyList<AdoThread>> GetPullRequestThreadsAsync(string repositoryId, int pullRequestId, CancellationToken ct) =>
        Answer(nameof(GetPullRequestThreadsAsync), Threads, repositoryId, pullRequestId);

    public Task<IReadOnlyList<AdoBranch>> ListBranchesAsync(string repositoryId, string? pattern, CancellationToken ct) =>
        Answer(nameof(ListBranchesAsync), Branches, repositoryId, pattern);

    public Task<AdoBranchChange> CreateBranchAsync(string repositoryId, string branch, string fromObjectId, CancellationToken ct) =>
        Answer(nameof(CreateBranchAsync), BranchChange, repositoryId, branch, fromObjectId);

    public Task<AdoBranchChange> DeleteBranchAsync(string repositoryId, string branch, string currentObjectId, CancellationToken ct) =>
        Answer(nameof(DeleteBranchAsync), BranchChange, repositoryId, branch, currentObjectId);

    public Task<AdoBranchComparison> CompareBranchesAsync(string repositoryId, string baseBranch, string target, CancellationToken ct) =>
        Answer(nameof(CompareBranchesAsync), Comparison, repositoryId, baseBranch, target);

    public Task<AdoRepository> GetRepositoryAsync(string repository, CancellationToken ct) =>
        Answer(nameof(GetRepositoryAsync), Repository, repository);

    public Task<AdoProject> GetProjectAsync(CancellationToken ct) =>
        Answer(nameof(GetProjectAsync), ProjectResult);

    private Task<T> Answer<T>(string method, T? result, params object?[] arguments)
    {
        Calls.Add(new FakeCall(method, arguments));
        return result is null
            ? Task.FromException<T>(new InvalidOperationException($"FakeAzureDevOpsClient has no result configured for {method}."))
            : Task.FromResult(result);
    }
}
