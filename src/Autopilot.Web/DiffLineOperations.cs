using Autopilot.Core.Diff;
using Autopilot.Core.Git;

namespace Autopilot.Web;

public sealed record LineCommentBody(string? File, string? Side, int? Line, string? Text);

/// <summary>The line-level diff of a run and the comments people leave on its lines (task 213).</summary>
public static class DiffLineOperations
{
    /// <summary>The parsed diff of the run's branch against the project's base branch.</summary>
    public static async Task<object> DiffLinesAsync(ProjectScope scope, long runId, CancellationToken ct)
    {
        var run = scope.Runs.Get(runId) ?? throw new NotFoundException($"There is no run {runId}.");
        if (string.IsNullOrWhiteSpace(run.Branch))
        {
            throw new NotFoundException($"Run {runId} has no branch to read the changed lines from.");
        }

        var baseName = scope.Settings.Read().Config.BaseBranch;
        try
        {
            var git = new GitClient(scope.Project.RepositoryFolder);
            var baseRef = await git.ResolveBranchAsync(baseName, ct).ConfigureAwait(false)
                ?? throw new ConflictException($"The base branch \"{baseName}\" cannot be read in the repository.");
            var head = await git.ResolveBranchAsync(run.Branch, ct).ConfigureAwait(false)
                ?? throw new ConflictException($"The branch \"{run.Branch}\" of run {runId} cannot be read in the repository. It may have been deleted.");
            var files = UnifiedDiffParser.Parse(await git.GetDiffAsync(baseRef.Commit, head.Commit, ct).ConfigureAwait(false));
            return new
            {
                runId,
                branch = run.Branch,
                baseBranch = baseName,
                added = files.Sum(f => f.Added),
                removed = files.Sum(f => f.Removed),
                files,
            };
        }
        catch (Exception ex) when (ex is not (ConflictException or OperationCanceledException))
        {
            throw new ConflictException($"The changed lines of run {runId} cannot be read: {ex.Message}");
        }
    }

    public static IReadOnlyList<LineComment> List(ProjectScope scope, string taskId) =>
        new LineCommentStore(scope.DataFolder).ForTask(taskId);

    public static LineComment Add(ProjectScope scope, long runId, LineCommentBody body)
    {
        var run = scope.Runs.Get(runId) ?? throw new NotFoundException($"There is no run {runId}.");
        return new LineCommentStore(scope.DataFolder).Add(
            run.WorkItemId, runId, body.File ?? string.Empty, body.Side ?? "new", body.Line ?? 0, body.Text ?? string.Empty,
            Environment.UserName, DateTimeOffset.UtcNow);
    }
}
