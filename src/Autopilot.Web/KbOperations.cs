using Autopilot.Core.Knowledge;

namespace Autopilot.Web;

/// <summary>The knowledge base proposals of one project: list the pending ones, accept or reject one.</summary>
public sealed class KbOperations
{
    public IReadOnlyList<object> Pending(ProjectScope scope) =>
        [.. Store(scope).List(KbProposalStatus.Pending).Select(Shape)];

    public object Accept(ProjectScope scope, long id)
    {
        var store = Store(scope);
        Require(store, id);
        return Shape(KbProposalApplier.Accept(store, scope.Project.RepositoryFolder, id, DateOnly.FromDateTime(DateTime.Now)));
    }

    public object Reject(ProjectScope scope, long id)
    {
        var store = Store(scope);
        Require(store, id);
        return Shape(KbProposalApplier.Reject(store, id));
    }

    private static KbProposalStore Store(ProjectScope scope) => new(scope.Workspace, scope.Project.Key);

    private static void Require(KbProposalStore store, long id)
    {
        if (store.Get(id) is null)
        {
            throw new NotFoundException($"There is no proposal {id}.");
        }
    }

    private static object Shape(KbProposal p) => new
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
        p.SourceTaskIds,
        status = p.Status.ToString().ToLowerInvariant(),
        p.CreatedAt,
    };
}
