using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Knowledge;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Autopilot.Web;

/// <summary>What a read of the Knowledge or Decisions page sees: the folder to read, what waits in the pull request, and when git was read.</summary>
public sealed record KbView(ProjectScope Scope, bool PullRequestMode, KbPending? Pending, DateTimeOffset At);

/// <summary>
/// Where a knowledge or decision change goes (ADR 0030). A project with a remote origin and a publisher keeps it on the
/// branch kb/updates (named by the project's branch template) and in ONE draft pull request that a person merges; the
/// page reads that branch's files for what is pending and marks them "Pending in PR #N". A project without either keeps
/// the change as uncommitted files in the project folder and lists them.
/// </summary>
public static class KbUpdateFlow
{
    private static readonly JsonSerializerOptions Web = Autopilot.Core.SharedFormats.WebJson;

    /// <summary>How long a computed view is read again without git work.</summary>
    public static readonly TimeSpan ViewLifetime = TimeSpan.FromSeconds(30);

    // One view per project data folder. The task is kept, not only its result, so requests that arrive together compute once.
    private static readonly ConcurrentDictionary<string, CachedView> Views = new(StringComparer.Ordinal);

    /// <summary>Gets the Debug timing lines of a view computation. Silent until the host sets it.</summary>
    public static ILogger Logger { get; set; } = NullLogger.Instance;

    /// <summary>Drops the project's cached view, so the next read computes it again.</summary>
    public static void Invalidate(ProjectScope scope) => Views.TryRemove(CacheKey(scope), out _);

    /// <summary>
    /// Saves a knowledge change (not a decision record). A project that keeps its knowledge in the workspace (ADR 0118) gets it
    /// written at once into the store, with nothing committed or pushed; any other project goes through <see cref="SaveAsync{T}"/>.
    /// </summary>
    public static async Task<JsonNode> SaveKnowledgeAsync<T>(ProjectScope scope, string summary, Func<ProjectScope, T> write, CancellationToken ct)
    {
        if (!KbWorkspaceStore.IsActive(scope))
        {
            return await SaveAsync(scope, summary, write, ct).ConfigureAwait(false);
        }

        var result = write(KbWorkspaceStore.StoreScope(scope));
        return Attach(result, "update", KbWorkspaceStore.Outcome(scope));
    }

    /// <summary>The view for the Knowledge page: the workspace store of a project that keeps its knowledge there, else <see cref="ViewAsync"/>.</summary>
    public static async Task<KbView> KnowledgeViewAsync(ProjectScope scope, CancellationToken ct, bool refresh = false) =>
        KbWorkspaceStore.IsActive(scope)
            ? new KbView(KbWorkspaceStore.StoreScope(scope), false, null, scope.Options.Clock.GetUtcNow())
            : await ViewAsync(scope, ct, refresh).ConfigureAwait(false);

    /// <summary>Saves a change: runs <paramref name="write"/> on the branch (or the project folder) and adds an "update" part to its result.</summary>
    public static async Task<JsonNode> SaveAsync<T>(ProjectScope scope, string summary, Func<ProjectScope, T> write, CancellationToken ct)
    {
        Invalidate(scope);
        try
        {
            return await SaveCoreAsync(scope, summary, write, ct).ConfigureAwait(false);
        }
        finally
        {
            // Also after a failure (part of it may be committed), and a read that ran during the save may hold the old state.
            Invalidate(scope);
        }
    }

    private static async Task<JsonNode> SaveCoreAsync<T>(ProjectScope scope, string summary, Func<ProjectScope, T> write, CancellationToken ct)
    {
        var branch = await OpenAsync(scope, null, ct).ConfigureAwait(false);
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

    /// <summary>
    /// The scope to read from: the branch's worktree while it holds pending changes, else the project folder. The answer is
    /// kept for <see cref="ViewLifetime"/> or until the base branch moves, and never asks the pull request host. With
    /// <paramref name="refresh"/> it is computed again and the host is asked whether the pull request is still open.
    /// </summary>
    public static async Task<KbView> ViewAsync(ProjectScope scope, CancellationToken ct, bool refresh = false)
    {
        var clock = scope.Options.Clock;
        if (scope.Options.KbPullRequests is null)
        {
            return new KbView(scope, false, null, clock.GetUtcNow());
        }

        var key = CacheKey(scope);
        while (true)
        {
            var mine = new CachedView(clock.GetUtcNow(), new Lazy<Task<Snapshot>>(() => ComputeAsync(scope, refresh)));
            var cached = refresh ? Views[key] = mine : Views.GetOrAdd(key, mine);
            var entry = new KeyValuePair<string, CachedView>(key, cached);
            // Computed before this request came, as opposed to still being computed for requests that arrived together.
            var earlier = cached.Snapshot.IsValueCreated && cached.Snapshot.Value.IsCompleted;
            var unusable = earlier && (!cached.Snapshot.Value.IsCompletedSuccessfully || cached.Snapshot.Value.Result.Error is not null);
            if (cached != mine && (unusable || clock.GetUtcNow() - cached.StartedAt >= ViewLifetime))
            {
                Views.TryRemove(entry);
                continue;
            }

            Snapshot snapshot;
            try
            {
                // The computation is shared, so one request that goes away stops waiting without stopping it.
                snapshot = await cached.Snapshot.Value.WaitAsync(ct).ConfigureAwait(false);
            }
            catch when (cached.Snapshot.Value.IsFaulted || cached.Snapshot.Value.IsCanceled)
            {
                Views.TryRemove(entry);
                throw;
            }

            if (snapshot.Error is not null)
            {
                Views.TryRemove(entry);
                if (refresh)
                {
                    throw new ConflictException(snapshot.Error);
                }
            }
            else if (earlier && snapshot.BaseRef is not null
                && await KbUpdateBranch.CommitOfAsync(scope.Project.RepositoryFolder, snapshot.BaseRef, ct).ConfigureAwait(false) != snapshot.BaseCommit)
            {
                Views.TryRemove(entry);
                continue;
            }

            var readScope = snapshot.Folder is not null && Directory.Exists(snapshot.Folder) ? OnFolder(scope, snapshot.Folder) : scope;
            return new KbView(readScope, snapshot.PullRequestMode, snapshot.Pending, snapshot.At);
        }
    }

    private static async Task<Snapshot> ComputeAsync(ProjectScope scope, bool checkRetired)
    {
        void Phase(string phase, TimeSpan elapsed) => Logger.LogDebug("Knowledge view of {Project}: {Phase} took {Milliseconds:0.#} ms",
            scope.Project.Key, phase, elapsed.TotalMilliseconds);

        var total = Stopwatch.StartNew();
        var at = scope.Options.Clock.GetUtcNow();
        try
        {
            var branch = await OpenAsync(scope, Phase, CancellationToken.None).ConfigureAwait(false);
            if (branch is null)
            {
                return new Snapshot(null, false, null, null, null, at, null);
            }

            try
            {
                var read = await branch.ReadAsync(checkRetired, Phase, CancellationToken.None).ConfigureAwait(false);
                var folder = read.Pending.Files.Count > 0 ? branch.WorktreeFolder : null;
                return new Snapshot(folder, true, read.Pending, read.BaseRef, read.BaseCommit, at, null);
            }
            catch (GitException e)
            {
                return new Snapshot(null, true, null, null, null, at, e.Message);
            }
        }
        finally
        {
            Phase("total", total.Elapsed);
        }
    }

    private static string CacheKey(ProjectScope scope) => Path.GetFullPath(scope.DataFolder);

    /// <summary>Reads through <see cref="ViewAsync"/> and adds the pending part to the result.</summary>
    public static async Task<JsonNode> ReadAsync(ProjectScope scope, CancellationToken ct, Func<KbView, object> read)
    {
        var view = await ViewAsync(scope, ct).ConfigureAwait(false);
        return Attach(read(view), "pending", Describe(view.Pending));
    }

    /// <summary>Like <see cref="ReadAsync"/> for the Knowledge page: reads the workspace store when the project keeps its knowledge there.</summary>
    public static async Task<JsonNode> ReadKnowledgeAsync(ProjectScope scope, CancellationToken ct, Func<KbView, object> read)
    {
        var view = await KnowledgeViewAsync(scope, ct).ConfigureAwait(false);
        return Attach(read(view), "pending", Describe(view.Pending));
    }

    /// <summary>Adds the pending part to a result a caller built itself from <paramref name="view"/>.</summary>
    public static JsonNode With(KbView view, object result) => Attach(result, "pending", Describe(view.Pending));

    private static async Task<KbUpdateBranch?> OpenAsync(ProjectScope scope, Action<string, TimeSpan>? timing, CancellationToken ct)
    {
        var publisherFactory = scope.Options.KbPullRequests;
        if (publisherFactory is null)
        {
            return null;
        }

        AutopilotConfig config;
        try { config = scope.Settings.Read().Config; }
        catch (ConfigException) { return null; }
        var watch = Stopwatch.StartNew();
        var publisher = await publisherFactory(scope.Project.RepositoryFolder, config, ct).ConfigureAwait(false);
        timing?.Invoke("open the publisher", watch.Elapsed);
        var branch = new KbUpdateBranch(scope.Project.RepositoryFolder, scope.DataFolder, config, publisher);
        watch.Restart();
        var available = await branch.IsAvailableAsync(ct).ConfigureAwait(false);
        timing?.Invoke("list remotes", watch.Elapsed);
        return available ? branch : null;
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

    // Error is set when git could not answer; such a snapshot is never kept.
    private sealed record Snapshot(string? Folder, bool PullRequestMode, KbPending? Pending, string? BaseRef, string? BaseCommit, DateTimeOffset At, string? Error);

    private sealed record CachedView(DateTimeOffset StartedAt, Lazy<Task<Snapshot>> Snapshot);

    /// <summary>Adds the <c>folder</c> group (ADR 0274) to a tree result. Without a group the result is returned as it is: no key.</summary>
    public static JsonNode WithFolder(JsonNode tree, object? folder)
    {
        if (folder is not null && tree is JsonObject node)
        {
            node["folder"] = JsonSerializer.SerializeToNode(folder, Web);
        }

        return tree;
    }

    private static JsonNode Attach(object? result, string name, object? part)
    {
        var node = JsonSerializer.SerializeToNode(result, Web) as JsonObject ?? [];
        node[name] = part is null ? null : JsonSerializer.SerializeToNode(part, Web);
        return node;
    }
}
