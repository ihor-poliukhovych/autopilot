using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autopilot.Core.Git;
using Autopilot.Core.Knowledge;

namespace Autopilot.Web;

/// <summary>The knowledge base proposals of one project: list the pending ones, accept, reject or refresh one, edit and accept one.</summary>
public sealed class KbOperations
{
    private static readonly JsonSerializerOptions Web = Autopilot.Core.SharedFormats.WebJson;

    /// <summary>
    /// The pending proposals. Each one is checked against the files an accept would write to (the kb/updates branch while
    /// it holds changes, else the project folder): one that cannot apply, such as a diff written against an older file,
    /// carries the reason in cannotApply so the page offers Refresh, or Edit and accept, instead of Accept.
    /// </summary>
    public async Task<IReadOnlyList<object>> PendingAsync(ProjectScope scope, CancellationToken ct)
    {
        var view = await KbUpdateFlow.ViewAsync(scope, ct).ConfigureAwait(false);
        var folder = view.Scope.Project.RepositoryFolder;
        var store = Store(scope);
        // A project that keeps its knowledge in the workspace checks a change against the store's file, else the repository's.
        return [.. store.List(KbProposalStatus.Pending).Select(p => ShapeChecked(p, UsesStore(scope, p.TargetPath) ? KbWorkspaceStore.ReadRoot(scope, p.TargetPath) : folder, scope.DataFolder, store))];
    }

    /// <summary>
    /// Applies the proposal on the kb/updates branch and its draft pull request (ADR 0030), or as uncommitted files without a
    /// remote. A proposal for the project skill is written next to the settings: nothing is committed or pushed.
    /// </summary>
    public async Task<object> AcceptAsync(ProjectScope scope, long id, CancellationToken ct)
    {
        var store = Store(scope);
        Require(store, id);
        var target = store.Get(id)!.TargetPath;
        if (ProjectSkill.IsAddress(target))
        {
            var done = KbProposalApplier.Accept(store, scope.Project.RepositoryFolder, id, DateOnly.FromDateTime(scope.Options.Clock.GetLocalNow().DateTime), dataFolder: scope.DataFolder);
            KbUpdateFlow.Invalidate(scope);
            return Shape(done, null, store);
        }

        if (UsesStore(scope, target))
        {
            KbWorkspaceStore.EnsureCopy(scope, target);
        }

        return await SaveFor(scope, target, $"accept proposal {id} for {target}",
            s => Shape(KbProposalApplier.Accept(store, s.Project.RepositoryFolder, id, DateOnly.FromDateTime(scope.Options.Clock.GetLocalNow().DateTime)), null, store), ct).ConfigureAwait(false);
    }

    public object Reject(ProjectScope scope, long id)
    {
        var store = Store(scope);
        Require(store, id);
        try
        {
            return Shape(KbProposalApplier.Reject(store, id), null, store);
        }
        finally
        {
            KbUpdateFlow.Invalidate(scope);
        }
    }

    /// <summary>
    /// Rebuilds an out-of-date change on the current file by a three-way merge (no model call, no file written). A clean merge is
    /// stored as a new revision of the same proposal; a conflict or a malformed diff changes nothing but the history.
    /// </summary>
    public async Task<JsonNode> RefreshAsync(ProjectScope scope, long id, CancellationToken ct)
    {
        var store = Store(scope);
        var proposal = RequirePendingChange(store, id);
        if (UsesStore(scope, proposal.TargetPath) && KbWorkspaceStore.ReadRoot(scope, proposal.TargetPath) == KbWorkspaceStore.Root(scope))
        {
            throw new ConflictException($"{proposal.TargetPath} is kept in the workspace and has no git history to rebuild the change from. Use Edit and accept, or reject the proposal.");
        }

        var view = await KbUpdateFlow.ViewAsync(scope, ct).ConfigureAwait(false);
        var reason = proposal.NeedsRewrite ? proposal.RewriteReason : KbProposalApplier.CannotApplyReason(view.Scope.Project.RepositoryFolder, proposal, dataFolder: scope.DataFolder);
        if (reason is null)
        {
            throw new ArgumentException($"Proposal {id} applies to the file as it is; there is nothing to refresh.");
        }

        if (KbProposalApplier.IsMalformedReason(reason))
        {
            return Outcome(Shape(proposal, reason, store), "malformed", reason);
        }

        if (ProjectSkill.IsAddress(proposal.TargetPath))
        {
            // The skill has no git history to merge from, so a person edits it.
            store.RecordConflict(id);
            KbUpdateFlow.Invalidate(scope);
            return Outcome(Shape(store.Get(id)!, reason, store), "conflict", reason);
        }

        var repo = scope.Project.RepositoryFolder;
        var path = proposal.TargetPath.Replace((char)92, (char)47).Trim().Trim((char)47);
        var baseCommit = proposal.BaseCommit;
        if (baseCommit.Length == 0)
        {
            var found = await GitClient.RunAsync(repo, ["log", "-1", "--before=" + proposal.CreatedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), "--format=%H", "--", path], ct).ConfigureAwait(false);
            baseCommit = found.ExitCode == 0 ? found.StandardOutput.Trim() : "";
        }

        if (baseCommit.Length == 0)
        {
            throw new ConflictException($"No earlier version of {proposal.TargetPath} was found, so the change cannot be rebuilt. Reject it; a later task can propose it again.");
        }

        var shown = await GitClient.RunAsync(repo, ["show", $"{baseCommit}:{path}"], ct).ConfigureAwait(false);
        if (shown.ExitCode != 0)
        {
            throw new ConflictException($"Git cannot read {proposal.TargetPath} at {baseCommit[..Math.Min(8, baseCommit.Length)]}: {shown.StandardError.Trim()}");
        }

        var full = KbProposalApplier.ResolveTarget(view.Scope.Project.RepositoryFolder, proposal.TargetPath);
        if (!File.Exists(full))
        {
            throw new ConflictException($"The knowledge base file '{proposal.TargetPath}' does not exist.");
        }

        var ours = await File.ReadAllTextAsync(full, ct).ConfigureAwait(false);
        switch (KbProposalRefresher.Merge(shown.StandardOutput, ours, proposal.Content))
        {
            case KbRefreshResult.Malformed m:
                return Outcome(Shape(proposal, reason, store), "malformed", m.Reason);
            case KbRefreshResult.Conflict c:
                store.RecordConflict(id);
                KbUpdateFlow.Invalidate(scope);
                return Outcome(Shape(store.Get(id)!, reason, store), "conflict", c.Reason);
            case KbRefreshResult.Merged merged:
                var diff = KbProposalRefresher.UnifiedDiff(ours, merged.Text);
                if (diff.Length == 0)
                {
                    throw new ConflictException($"{proposal.TargetPath} already has this change. Reject the proposal.");
                }

                var head = await GitClient.RunAsync(repo, ["log", "-1", "--format=%H", "--", path], ct).ConfigureAwait(false);
                if (!store.Refresh(id, diff, head.ExitCode == 0 ? head.StandardOutput.Trim() : ""))
                {
                    throw new KbProposalException($"Proposal {id} was decided meanwhile.");
                }

                KbUpdateFlow.Invalidate(scope);
                return Outcome(Shape(store.Get(id)!, null, store), "merged", null);
        }

        throw new InvalidOperationException("Unreachable.");
    }

    /// <summary>What the "Edit and accept" editor shows: the current file next to the proposed change.</summary>
    public async Task<object> EditAsync(ProjectScope scope, long id, CancellationToken ct)
    {
        var store = Store(scope);
        var proposal = RequirePendingChange(store, id);
        var view = await KbUpdateFlow.ViewAsync(scope, ct).ConfigureAwait(false);
        var readRoot = UsesStore(scope, proposal.TargetPath) ? KbWorkspaceStore.ReadRoot(scope, proposal.TargetPath) : view.Scope.Project.RepositoryFolder;
        var full = IsSkill(proposal) ? ProjectSkill.FilePath(readRoot, scope.DataFolder) : KbProposalApplier.ResolveTarget(readRoot, proposal.TargetPath);
        if (!File.Exists(full))
        {
            throw new ConflictException($"The knowledge base file '{proposal.TargetPath}' does not exist.");
        }

        var reason = proposal.NeedsRewrite ? proposal.RewriteReason : KbProposalApplier.CannotApplyReason(readRoot, proposal, dataFolder: scope.DataFolder);
        return new
        {
            path = proposal.TargetPath,
            text = await File.ReadAllTextAsync(full, ct).ConfigureAwait(false),
            version = KnowledgeWriter.VersionOf(full),
            diff = proposal.Content,
            addedLines = AddedLines(proposal.Content),
            malformed = KbProposalApplier.IsMalformedReason(reason),
        };
    }

    /// <summary>Writes the person's text instead of the diff, through the same kb/updates flow as Accept.</summary>
    public async Task<object> EditAcceptAsync(ProjectScope scope, long id, string? text, string? version, CancellationToken ct)
    {
        var store = Store(scope);
        var proposal = RequirePendingChange(store, id);
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("The text must not be empty.");
        }

        if (IsSkill(proposal))
        {
            RequireSameVersion(ProjectSkill.FilePath(scope.Project.RepositoryFolder, scope.DataFolder), proposal, version);
            var done = KbProposalApplier.AcceptEdited(store, scope.Project.RepositoryFolder, id, text, DateOnly.FromDateTime(scope.Options.Clock.GetLocalNow().DateTime), dataFolder: scope.DataFolder);
            KbUpdateFlow.Invalidate(scope);
            return Shape(done, null, store);
        }

        if (UsesStore(scope, proposal.TargetPath))
        {
            KbWorkspaceStore.EnsureCopy(scope, proposal.TargetPath);
        }

        return await SaveFor(scope, proposal.TargetPath, $"accept proposal {id} for {proposal.TargetPath} (edited)", s =>
        {
            var full = KbProposalApplier.ResolveTarget(s.Project.RepositoryFolder, proposal.TargetPath);
            RequireSameVersion(full, proposal, version);

            return Shape(KbProposalApplier.AcceptEdited(store, s.Project.RepositoryFolder, id, text, DateOnly.FromDateTime(scope.Options.Clock.GetLocalNow().DateTime)), null, store);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>How many proposals wait: the length of <see cref="PendingAsync"/>, without checking them against the files.</summary>
    public int PendingCount(ProjectScope scope) => Store(scope).List(KbProposalStatus.Pending).Count;

    private static bool IsSkill(KbProposal proposal) => ProjectSkill.IsAddress(proposal.TargetPath);

    private static void RequireSameVersion(string full, KbProposal proposal, string? version)
    {
        if (!File.Exists(full) || string.IsNullOrWhiteSpace(version) || !string.Equals(version.Trim(), KnowledgeWriter.VersionOf(full), StringComparison.OrdinalIgnoreCase))
        {
            throw new ConflictException($"{proposal.TargetPath} changed since the editor was opened. Nothing was written.");
        }
    }

    // A change to a knowledge entry (not a decision record or the project skill) of a project that keeps its knowledge in the workspace goes to the store.
    private static bool UsesStore(ProjectScope scope, string targetPath) =>
        !KbProposalApplier.IsAdrPath(targetPath) && !ProjectSkill.IsAddress(targetPath) && KbWorkspaceStore.IsActive(scope);

    private static Task<JsonNode> SaveFor<T>(ProjectScope scope, string targetPath, string summary, Func<ProjectScope, T> write, CancellationToken ct) =>
        UsesStore(scope, targetPath)
            ? KbUpdateFlow.SaveKnowledgeAsync(scope, summary, write, ct)
            : KbUpdateFlow.SaveAsync(scope, summary, write, ct);

    private static KbProposalStore Store(ProjectScope scope) => new(scope.Workspace, scope.Project.Key);

    private static void Require(KbProposalStore store, long id)
    {
        if (store.Get(id) is null)
        {
            throw new NotFoundException($"There is no proposal {id}.");
        }
    }

    private static KbProposal RequirePendingChange(KbProposalStore store, long id)
    {
        Require(store, id);
        var proposal = store.Get(id)!;
        if (proposal.Status != KbProposalStatus.Pending)
        {
            throw new KbProposalException($"Proposal {id} is {proposal.Status.ToString().ToLowerInvariant()}, not pending.");
        }

        return proposal.Kind == KbProposalKind.ChangeEntry
            ? proposal
            : throw new ArgumentException("Only a change of an entry can be refreshed or edited here.");
    }

    private static JsonNode Outcome(object shape, string refresh, string? reason)
    {
        var node = JsonSerializer.SerializeToNode(shape, Web) as JsonObject ?? [];
        node["refresh"] = refresh;
        node["reason"] = reason;
        return node;
    }

    /// <summary>The readable added lines of a diff, without the plus sign.</summary>
    private static string[] AddedLines(string diff) =>
        [.. diff.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Where(l => l.StartsWith('+') && !l.StartsWith("+++", StringComparison.Ordinal)).Select(l => l[1..])];

    private static object ShapeChecked(KbProposal p, string folder, string dataFolder, KbProposalStore store)
    {
        if (p.NeedsRewrite)
        {
            return Shape(p, null, store);
        }

        var reason = KbProposalApplier.CannotApplyReason(folder, p, dataFolder: dataFolder);
        return Shape(p, reason, store, reason is null ? KbProposalApplier.AfterText(folder, p, dataFolder: dataFolder) : null);
    }

    private static object Shape(KbProposal p, string? cannotApply, KbProposalStore store, string? after = null)
    {
        var reason = p.NeedsRewrite ? p.RewriteReason : cannotApply;
        return new
        {
            p.Id,
            kind = p.Kind.ToString(),
            p.TargetPath,
            // A change carries a unified diff; a new entry carries its text, which the page shows as added lines.
            diff = p.Kind == KbProposalKind.ChangeEntry ? p.Content : null,
            content = p.Content,
            p.Reason,
            needsRewrite = p.NeedsRewrite,
            rewriteReason = p.RewriteReason,
            cannotApply,
            p.SourceTaskIds,
            status = p.Status.ToString().ToLowerInvariant(),
            p.CreatedAt,
            revision = p.Revision,
            edited = p.Edited,
            refreshedAt = store.RefreshedAt(p.Id),
            malformed = p.Kind == KbProposalKind.ChangeEntry && KbProposalApplier.IsMalformedReason(reason),
            conflict = p.Kind == KbProposalKind.ChangeEntry && store.HasConflict(p),
            addedLines = p.Kind == KbProposalKind.ChangeEntry ? AddedLines(p.Content) : [],
            // The entry as it reads after the change, for the Result view; null when the change does not apply.
            result = p.Kind == KbProposalKind.ChangeEntry && p.Status == KbProposalStatus.Pending && !p.NeedsRewrite && cannotApply is null ? after : null,
        };
    }
}

/// <summary>Request body of POST .../edit-accept: the edited file text and the version (hash) of the file it was opened with.</summary>
public sealed record EditAcceptBody(string? Text, string? Version);
