using Autopilot.Core.Knowledge;

namespace Autopilot.Web;

/// <summary>The knowledge base proposals of one project: list the pending ones, accept or reject one.</summary>
public sealed class KbOperations
{
    /// <summary>
    /// The pending proposals. Each one is checked against the files an accept would write to (the kb/updates branch while
    /// it holds changes, else the project folder): one that cannot apply, such as a diff written against an older file,
    /// carries the reason in cannotApply so the page offers Reject only.
    /// </summary>
    public async Task<IReadOnlyList<object>> PendingAsync(ProjectScope scope, CancellationToken ct)
    {
        var view = await KbUpdateFlow.ViewAsync(scope, ct).ConfigureAwait(false);
        var folder = view.Scope.Project.RepositoryFolder;
        return [.. Store(scope).List(KbProposalStatus.Pending).Select(p => Shape(p, p.NeedsRewrite ? null : KbProposalApplier.CannotApplyReason(folder, p)))];
    }

    /// <summary>Applies the proposal on the kb/updates branch and its draft pull request (ADR 0030), or as uncommitted files without a remote.</summary>
    public async Task<object> AcceptAsync(ProjectScope scope, long id, CancellationToken ct)
    {
        var store = Store(scope);
        Require(store, id);
        var target = store.Get(id)!.TargetPath;
        return await KbUpdateFlow.SaveAsync(scope, $"accept proposal {id} for {target}",
            s => Shape(KbProposalApplier.Accept(store, s.Project.RepositoryFolder, id, DateOnly.FromDateTime(DateTime.Now))), ct).ConfigureAwait(false);
    }

    public object Reject(ProjectScope scope, long id)
    {
        var store = Store(scope);
        Require(store, id);
        try
        {
            return Shape(KbProposalApplier.Reject(store, id));
        }
        finally
        {
            KbUpdateFlow.Invalidate(scope);
        }
    }

    /// <summary>How many proposals wait: the length of <see cref="PendingAsync"/>, without checking them against the files.</summary>
    public int PendingCount(ProjectScope scope) => Store(scope).List(KbProposalStatus.Pending).Count;

    private static KbProposalStore Store(ProjectScope scope) => new(scope.Workspace, scope.Project.Key);

    private static void Require(KbProposalStore store, long id)
    {
        if (store.Get(id) is null)
        {
            throw new NotFoundException($"There is no proposal {id}.");
        }
    }

    private static object Shape(KbProposal p) => Shape(p, null);

    private static object Shape(KbProposal p, string? cannotApply) => new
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
    };
}
