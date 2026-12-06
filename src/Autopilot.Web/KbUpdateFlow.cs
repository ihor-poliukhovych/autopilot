using System.Text.Json;
using System.Text.Json.Nodes;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Knowledge;

namespace Autopilot.Web;

/// <summary>What a read of the Knowledge or Decisions page sees: the folder to read, and what waits in the pull request.</summary>
public sealed record KbView(ProjectScope Scope, bool PullRequestMode, KbPending? Pending);

/// <summary>
/// Where a knowledge or decision change goes (ADR 0030). A project with a remote origin and a publisher keeps it on the
/// branch kb/updates (named by the project's branch template) and in ONE draft pull request that a person merges; the
/// page reads that branch's files for what is pending and marks them "Pending in PR #N". A project without either keeps
/// the change as uncommitted files in the project folder and lists them.
/// </summary>
public static class KbUpdateFlow
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Saves a change: runs <paramref name="write"/> on the branch (or the project folder) and adds an "update" part to its result.</summary>
    public static async Task<JsonNode> SaveAsync<T>(ProjectScope scope, string summary, Func<ProjectScope, T> write, CancellationToken ct)
    {
        var branch = await OpenAsync(scope, ct).ConfigureAwait(false);
        if (branch is null)
        {
            var result = write(scope);
            return Attach(result, "update", await WorkingTreeAsync(scope, ct).ConfigureAwait(false));
        }

        try
        {
            var (saved, outcome) = await branch.SaveAsync(folder => write(OnFolder(scope, folder)), summary, ct).ConfigureAwait(false);
            return Attach(saved, "update", Describe(outcome));
        }
        catch (GitException e)
        {
            throw new ConflictException(e.Message);
        }
    }

    /// <summary>The scope to read from: the branch's worktree while it holds pending changes, else the project folder.</summary>
    public static async Task<KbView> ViewAsync(ProjectScope scope, CancellationToken ct)
    {
        var branch = await OpenAsync(scope, ct).ConfigureAwait(false);
        if (branch is null)
        {
            return new KbView(scope, false, null);
        }

        try
        {
            var pending = await branch.PendingAsync(ct).ConfigureAwait(false);
            return pending.Files.Count > 0 && Directory.Exists(branch.WorktreeFolder)
                ? new KbView(OnFolder(scope, branch.WorktreeFolder), true, pending)
                : new KbView(scope, true, pending);
        }
        catch (GitException)
        {
            return new KbView(scope, true, null);
        }
    }

    /// <summary>Reads through <see cref="ViewAsync"/> and adds the pending part to the result.</summary>
    public static async Task<JsonNode> ReadAsync(ProjectScope scope, CancellationToken ct, Func<KbView, object> read)
    {
        var view = await ViewAsync(scope, ct).ConfigureAwait(false);
        return Attach(read(view), "pending", Describe(view.Pending));
    }

    /// <summary>Adds the pending part to a result a caller built itself from <paramref name="view"/>.</summary>
    public static JsonNode With(KbView view, object result) => Attach(result, "pending", Describe(view.Pending));

    private static async Task<KbUpdateBranch?> OpenAsync(ProjectScope scope, CancellationToken ct)
    {
        var publisherFactory = scope.Options.KbPullRequests;
        if (publisherFactory is null)
        {
            return null;
        }

        AutopilotConfig config;
        try { config = scope.Settings.Read().Config; }
        catch (ConfigException) { return null; }
        var publisher = await publisherFactory(scope.Project.RepositoryFolder, config, ct).ConfigureAwait(false);
        var branch = new KbUpdateBranch(scope.Project.RepositoryFolder, scope.DataFolder, config, publisher);
        return await branch.IsAvailableAsync(ct).ConfigureAwait(false) ? branch : null;
    }

    private static ProjectScope OnFolder(ProjectScope scope, string folder) =>
        new(scope.Options, scope.Project with { RepositoryFolder = folder });

    private static object? Describe(KbPending? pending) => pending is null || pending.Files.Count == 0
        ? null
        : new { branch = pending.Branch, number = pending.Number, url = pending.Url, files = pending.Files };

    private static object Describe(KbUpdateOutcome outcome) =>
        new { mode = outcome.Mode, branch = outcome.Branch, number = outcome.Number, url = outcome.Url, files = outcome.Files, commit = outcome.Commit };

    // The uncommitted files of the knowledge and decisions folders, read with git status (null when the folder is not a repository).
    private static async Task<object> WorkingTreeAsync(ProjectScope scope, CancellationToken ct)
    {
        var root = scope.Project.RepositoryFolder;
        IReadOnlyList<object>? files = null;
        if (Directory.Exists(Path.Combine(root, ".git")) || File.Exists(Path.Combine(root, ".git")))
        {
            try
            {
                var result = await GitClient.RunAsync(root, ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--", KnowledgeScanner.DefaultKbPath, KnowledgeScanner.AdrPath], ct).ConfigureAwait(false);
                files = result.Succeeded ? DecisionRecords.ParseStatus(result.StandardOutput) : null;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                files = null;
            }
        }

        return new { mode = KbUpdateOutcome.WorkingTreeMode, files };
    }

    private static JsonNode Attach(object? result, string name, object? part)
    {
        var node = JsonSerializer.SerializeToNode(result, Web) as JsonObject ?? [];
        node[name] = part is null ? null : JsonSerializer.SerializeToNode(part, Web);
        return node;
    }
}
