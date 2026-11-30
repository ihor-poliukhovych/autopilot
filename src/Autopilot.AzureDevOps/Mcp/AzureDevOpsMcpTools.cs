using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;

namespace Autopilot.AzureDevOps.Mcp;

/// <summary>
/// The read-only Azure DevOps tools of <c>autopilot ado mcp</c>. Every tool only reads through
/// <see cref="IAzureDevOpsClient"/>; there is no write tool here (write tools come in a follow-up that
/// uses the shared write-tool audit). Every answer is one JSON object with at most <see cref="MaxItems"/> items.
/// </summary>
public sealed class AzureDevOpsMcpTools(IAzureDevOpsClient client, string? repository)
{
    public const int MaxItems = 200;
    public const int DefaultTop = 50;
    public const int MaxTextLength = 20_000;

    private const string HeadsPrefix = "refs/heads/";

    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly IAzureDevOpsClient _client = client ?? throw new ArgumentNullException(nameof(client));

    [Description("Shows one work item: id, revision and its fields (title, state, type, assignee, description, acceptance criteria, tags and the rest). Read-only.")]
    public async Task<string> WorkItemShowAsync(
        [Description("The work item id.")] int id,
        CancellationToken cancellationToken = default)
    {
        if (id <= 0)
        {
            throw new McpException("id must be a positive work item id.");
        }

        var item = (await Call(() => _client.GetWorkItemsAsync([id], cancellationToken)).ConfigureAwait(false)).FirstOrDefault()
            ?? throw new McpException($"Work item {id} was not found.");
        return Serialize(new { workItem = ToJson(item) });
    }

    [Description("Runs a WIQL query and returns the matching work items (id, type, state, title, assignee, tags), in the query's order. Read-only.")]
    public async Task<string> WorkItemQueryAsync(
        [Description("A WIQL query, for example SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = @project AND [System.State] = 'Active'.")] string wiql,
        [Description("Maximum number of work items to return, 1 to 200. Default 50.")] int? top = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(wiql))
        {
            throw new McpException("wiql is required.");
        }

        var take = Clamp(top);
        var ids = await Call(() => _client.QueryWorkItemIdsAsync(wiql, take, cancellationToken)).ConfigureAwait(false);
        var page = ids.Take(take).ToList();
        var items = page.Count == 0 ? [] : await Call(() => _client.GetWorkItemsAsync(page, cancellationToken)).ConfigureAwait(false);
        return Serialize(new
        {
            returned = items.Count,
            workItems = items.Select(i => new
            {
                id = i.Id,
                type = i.GetString(WorkItemFields.WorkItemType),
                state = i.GetString(WorkItemFields.State),
                title = i.GetString(WorkItemFields.Title),
                assignedTo = i.GetIdentityName(WorkItemFields.AssignedTo),
                tags = i.GetString(WorkItemFields.Tags),
            }),
        });
    }

    [Description("Lists pull requests of the project's repository, newest first: id, title, state, draft flag, source and target branch. Read-only.")]
    public async Task<string> PullRequestListAsync(
        [Description("active, abandoned, completed or all. Default active.")] string? status = null,
        [Description("Maximum number of pull requests to return, 1 to 200. Default 50.")] int? top = null,
        CancellationToken cancellationToken = default)
    {
        var wanted = string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToLowerInvariant();
        if (wanted is not (null or "active" or "abandoned" or "completed" or "all"))
        {
            throw new McpException("status must be active, abandoned, completed or all.");
        }

        var repo = await RepositoryIdAsync(cancellationToken).ConfigureAwait(false);
        var take = Clamp(top);
        var pulls = await Call(() => _client.ListPullRequestsAsync(repo, new PullRequestQuery(null, wanted, take), cancellationToken)).ConfigureAwait(false);
        return Serialize(new { returned = Math.Min(take, pulls.Count), pullRequests = pulls.Take(take).Select(ToJson) });
    }

    [Description("Shows one pull request of the project's repository: title, description, state, draft flag, branches and web link. Read-only.")]
    public async Task<string> PullRequestShowAsync(
        [Description("The pull request id.")] int id,
        CancellationToken cancellationToken = default)
    {
        RequirePositive(id);
        var repo = await RepositoryIdAsync(cancellationToken).ConfigureAwait(false);
        var pull = await Call(() => _client.GetPullRequestAsync(repo, id, cancellationToken)).ConfigureAwait(false);
        return Serialize(new { pullRequest = ToJson(pull) });
    }

    [Description("Lists the comment threads of one pull request: status, file path and the comments with their authors. Read-only.")]
    public async Task<string> PullRequestThreadsAsync(
        [Description("The pull request id.")] int id,
        CancellationToken cancellationToken = default)
    {
        RequirePositive(id);
        var repo = await RepositoryIdAsync(cancellationToken).ConfigureAwait(false);
        var threads = await Call(() => _client.GetPullRequestThreadsAsync(repo, id, cancellationToken)).ConfigureAwait(false);
        return Serialize(new
        {
            pullRequestId = id,
            threadCount = threads.Count,
            returned = Math.Min(MaxItems, threads.Count),
            threads = threads.Take(MaxItems).Select(t => new
            {
                id = t.Id,
                status = t.Status,
                filePath = t.FilePath,
                comments = t.Comments.Where(c => !c.IsDeleted).Select(c => new
                {
                    id = c.Id,
                    author = c.Author,
                    content = c.Content is null ? null : Truncate(c.Content),
                }),
            }),
        });
    }

    [Description("Lists branches of the project's repository with their head commit. Read-only.")]
    public async Task<string> BranchListAsync(
        [Description("Only branches whose name starts with this text, for example autopilot/. Omit for every branch.")] string? pattern = null,
        CancellationToken cancellationToken = default)
    {
        var repo = await RepositoryIdAsync(cancellationToken).ConfigureAwait(false);
        var filter = string.IsNullOrWhiteSpace(pattern) ? null : Strip(pattern);
        var branches = await Call(() => _client.ListBranchesAsync(repo, filter, cancellationToken)).ConfigureAwait(false);
        return Serialize(new
        {
            branchCount = branches.Count,
            returned = Math.Min(MaxItems, branches.Count),
            branches = branches.Take(MaxItems).Select(b => new { name = Strip(b.Name), objectId = b.ObjectId }),
        });
    }

    [Description("Compares two branches of the project's repository: how many commits the target is ahead of and behind the base, and their common commit. Read-only.")]
    public async Task<string> BranchCompareAsync(
        [Description("The base branch, for example main.")] string baseBranch,
        [Description("The branch to compare with the base.")] string target,
        CancellationToken cancellationToken = default)
    {
        var from = Strip(baseBranch) ?? throw new McpException("baseBranch is required.");
        var to = Strip(target) ?? throw new McpException("target is required.");
        var repo = await RepositoryIdAsync(cancellationToken).ConfigureAwait(false);
        var comparison = await Call(() => _client.CompareBranchesAsync(repo, from, to, cancellationToken)).ConfigureAwait(false);
        return Serialize(new
        {
            baseBranch = from,
            target = to,
            ahead = comparison.Ahead,
            behind = comparison.Behind,
            commonCommit = comparison.CommonCommit,
        });
    }

    [Description("Shows the project's Azure DevOps repository: id, name, default branch, web and clone links. Read-only.")]
    public async Task<string> RepositoryInfoAsync(CancellationToken cancellationToken = default)
    {
        var repo = await RepositoryAsync(cancellationToken).ConfigureAwait(false);
        return Serialize(new
        {
            repository = new
            {
                id = repo.Id,
                name = repo.Name,
                projectId = repo.ProjectId,
                defaultBranch = Strip(repo.DefaultBranch),
                webUrl = repo.WebUrl,
                remoteUrl = repo.RemoteUrl,
            },
        });
    }

    [Description("Shows the project's Azure DevOps project: id and name. Read-only.")]
    public async Task<string> ProjectInfoAsync(CancellationToken cancellationToken = default)
    {
        var project = await Call(() => _client.GetProjectAsync(cancellationToken)).ConfigureAwait(false);
        return Serialize(new { project = new { id = project.Id, name = project.Name } });
    }

    private static object ToJson(AdoWorkItem item)
    {
        var fields = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in item.Fields)
        {
            fields[name] = value.ValueKind switch
            {
                JsonValueKind.String => Truncate(value.GetString()!),
                JsonValueKind.Object when value.TryGetProperty("displayName", out var display) && display.ValueKind == JsonValueKind.String => display.GetString(),
                _ => value,
            };
        }

        return new { id = item.Id, rev = item.Rev, fields };
    }

    private static object ToJson(AdoPullRequest pull) => new
    {
        id = pull.PullRequestId,
        title = pull.Title,
        status = pull.Status,
        isDraft = pull.IsDraft,
        sourceBranch = Strip(pull.SourceBranch),
        targetBranch = Strip(pull.TargetBranch),
        webUrl = pull.WebUrl,
        description = pull.Description is null ? null : Truncate(pull.Description),
    };

    private async Task<AdoRepository> RepositoryAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repository))
        {
            throw new McpException("This project has no Azure DevOps repository setting (modules.*.settings.repository), so repository tools cannot run.");
        }

        return await Call(() => _client.GetRepositoryAsync(repository, ct)).ConfigureAwait(false);
    }

    private async Task<string> RepositoryIdAsync(CancellationToken ct) => (await RepositoryAsync(ct).ConfigureAwait(false)).Id;

    /// <summary>Turns a connector failure into a tool error the agent can read, instead of a hidden internal error.</summary>
    private static async Task<T> Call<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AzureDevOpsException or AzureDevOpsAuthException or HttpRequestException)
        {
            throw new McpException($"Azure DevOps: {ex.Message}");
        }
    }

    private static void RequirePositive(int id)
    {
        if (id <= 0)
        {
            throw new McpException("id must be a positive pull request id.");
        }
    }

    private static int Clamp(int? top) => Math.Clamp(top ?? DefaultTop, 1, MaxItems);

    private static string? Strip(string? name)
    {
        name = name?.Trim();
        if (name is not null && name.StartsWith(HeadsPrefix, StringComparison.Ordinal))
        {
            name = name[HeadsPrefix.Length..];
        }

        return string.IsNullOrEmpty(name) ? null : name;
    }

    private static string Truncate(string text) =>
        text.Length <= MaxTextLength ? text : string.Concat(text.AsSpan(0, MaxTextLength), $"... ({text.Length - MaxTextLength} more characters)");

    private static string Serialize(object value) => JsonSerializer.Serialize(value, JsonOptions);
}
