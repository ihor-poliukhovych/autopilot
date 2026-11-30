namespace Autopilot.AzureDevOps;

/// <summary>
/// The Azure DevOps operations the pr, workitem and branch commands use. <see cref="AzureDevOpsClient"/>
/// implements it; tests can use a fake instead.
/// </summary>
public interface IAzureDevOpsClient
{
    Task<AdoWorkItemChange> CreateWorkItemAsync(WorkItemCreate request, CancellationToken ct);

    Task<AdoWorkItemChange> LinkWorkItemToPullRequestAsync(
        int workItemId, string projectId, string repositoryId, int pullRequestId, CancellationToken ct);

    Task<int> UpdateWorkItemAsync(
        int workItemId, int? expectedRev, IReadOnlyList<WorkItemPatchOp> ops, bool validateOnly, CancellationToken ct);

    Task AddCommentAsync(int workItemId, string htmlText, CancellationToken ct);

    Task<IReadOnlyList<AdoWorkItem>> GetWorkItemsAsync(IReadOnlyList<int> ids, CancellationToken ct);

    Task<IReadOnlyList<int>> QueryWorkItemIdsAsync(string wiql, int top, CancellationToken ct);

    Task<AdoPullRequest> GetPullRequestAsync(string repositoryId, int pullRequestId, CancellationToken ct);

    Task<IReadOnlyList<AdoPullRequest>> ListPullRequestsAsync(string repositoryId, PullRequestQuery query, CancellationToken ct);

    Task<AdoPullRequest> CreateDraftPullRequestAsync(string repositoryId, PullRequestCreate request, CancellationToken ct);

    Task<AdoPullRequestChange> UpdatePullRequestTargetBranchAsync(string repositoryId, int pullRequestId, string targetBranch, CancellationToken ct);

    Task<AdoPullRequestChange> SetPullRequestDraftAsync(string repositoryId, int pullRequestId, bool isDraft, CancellationToken ct);

    Task<AdoPullRequestChange> AbandonPullRequestAsync(string repositoryId, int pullRequestId, CancellationToken ct);

    Task<IReadOnlyList<AdoThread>> GetPullRequestThreadsAsync(string repositoryId, int pullRequestId, CancellationToken ct);

    Task<IReadOnlyList<AdoBranch>> ListBranchesAsync(string repositoryId, string? pattern, CancellationToken ct);

    Task<AdoBranchChange> CreateBranchAsync(string repositoryId, string branch, string fromObjectId, CancellationToken ct);

    Task<AdoBranchChange> DeleteBranchAsync(string repositoryId, string branch, string currentObjectId, CancellationToken ct);

    Task<AdoBranchComparison> CompareBranchesAsync(string repositoryId, string baseBranch, string target, CancellationToken ct);

    Task<AdoRepository> GetRepositoryAsync(string repository, CancellationToken ct);

    Task<AdoProject> GetProjectAsync(CancellationToken ct);
}
