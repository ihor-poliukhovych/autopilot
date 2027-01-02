using Autopilot.Core;
using Autopilot.Core.Diff;
using Autopilot.Core.Git;
using Autopilot.Core.Jobs;
using Autopilot.Core.Local;
using Autopilot.Core.Scheduling;

namespace Autopilot.Web;

public sealed record LineCommentBody(string? File, string? Side, int? Line, string? Text);

public sealed record LineCommentEdit(string? Text);

/// <summary>The person's confirm for a rework run: the comments the dialog listed.</summary>
public sealed record ReworkBody(bool? Confirm, IReadOnlyList<string>? CommentIds);

/// <summary>The line-level diff of a run and the comments people leave on its lines.</summary>
public static class DiffLineOperations
{
    /// <summary>
    /// The parsed diff of the run's branch against the run's base commit, or against the project's base branch when the
    /// run has no base commit that can be read.
    /// </summary>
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
            var baseCommit = await RunOperations.ReadBaseCommitAsync(scope, run, ct).ConfigureAwait(false);
            if (baseCommit is null || await git.TryGetCommitAsync(baseCommit, ct).ConfigureAwait(false) is null)
            {
                var baseRef = await git.ResolveBranchAsync(baseName, ct).ConfigureAwait(false)
                    ?? throw new ConflictException($"The base branch \"{baseName}\" cannot be read in the repository.");
                baseCommit = baseRef.Commit;
            }

            var head = await git.ResolveBranchAsync(run.Branch, ct).ConfigureAwait(false)
                ?? throw new ConflictException($"The branch \"{run.Branch}\" of run {runId} cannot be read in the repository. It may have been deleted.");
            var files = UnifiedDiffParser.Parse(await git.GetDiffAsync(baseCommit, head.Commit, ct).ConfigureAwait(false));
            return new
            {
                runId,
                branch = run.Branch,
                baseBranch = baseName,
                head = head.Commit,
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

    /// <summary>Changes the text of a comment before it goes into a rework run. The pull request thread is not touched.</summary>
    public static LineComment Edit(ProjectScope scope, string commentId, LineCommentEdit body)
    {
        try
        {
            return new LineCommentStore(scope.DataFolder).Edit(commentId, body.Text ?? string.Empty);
        }
        catch (KeyNotFoundException ex)
        {
            throw new NotFoundException(ex.Message);
        }
        catch (CommentLockedException ex)
        {
            throw new ConflictException(ex.Message);
        }
    }

    /// <summary>Removes the local copy of a comment before it goes into a rework run. A thread already on the pull request stays.</summary>
    public static void Delete(ProjectScope scope, string commentId)
    {
        try
        {
            new LineCommentStore(scope.DataFolder).Delete(commentId);
        }
        catch (KeyNotFoundException ex)
        {
            throw new NotFoundException(ex.Message);
        }
        catch (CommentLockedException ex)
        {
            throw new ConflictException(ex.Message);
        }
    }

    /// <summary>
    /// What the Changed lines section needs besides the diff: the task's comments, whether comments are mirrored to the run's
    /// pull request, and the run of the task that is active now (a rework in progress or any other run).
    /// </summary>
    public static object State(ProjectScope scope, string taskId, long runId)
    {
        var run = scope.Runs.Get(runId) ?? throw new NotFoundException($"There is no run {runId}.");
        var config = scope.Settings.Read().Config;
        var mirror = scope.Options.LineMirror;
        var pullRequestId = PullRequestOf(run);
        var active = scope.Jobs.List().FirstOrDefault(j => j.IsActive && string.Equals(j.WorkItemId, taskId, StringComparison.Ordinal));
        return new
        {
            comments = new LineCommentStore(scope.DataFolder).ForTask(taskId),
            mirror = new { enabled = mirror is not null && mirror.Handles(config) && pullRequestId is not null, pullRequestId },
            active = active is null ? null : new { jobId = active.Id, kind = active.Kind, step = active.Step ?? active.Status.ToString().ToLowerInvariant() },
            busy = active is not null || scope.Lock.Holder(scope.Project.Key) is not null,
        };
    }

    private static int? PullRequestOf(Autopilot.Core.Runs.RunRecord run)
    {
        // The address the run stored, else one its message names.
        var text = run.PullRequest is { Length: > 0 } stored ? stored : run.Message;
        var match = text is { Length: > 0 } message ? PullRequestUrl.Match(message) : null;
        return match is { Success: true } && int.TryParse(match.Groups[1].Value, out var id) ? id : null;
    }

    /// <summary>Saves the comment, then mirrors it to the pull request when the tracker is Azure DevOps and the run has one.</summary>
    public static async Task<LineComment> AddAsync(ProjectScope scope, long runId, LineCommentBody body, CancellationToken ct)
    {
        var run = scope.Runs.Get(runId) ?? throw new NotFoundException($"There is no run {runId}.");
        var saved = new LineCommentStore(scope.DataFolder).Add(
            run.WorkItemId, runId, body.File ?? string.Empty, body.Side ?? "new", body.Line ?? 0, body.Text ?? string.Empty,
            Environment.UserName, scope.Options.Clock.GetUtcNow());
        return await MirrorAsync(scope, saved.Id, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Posts the comment as a PR thread. Skipped (comment unchanged) for any other tracker or a run without a pull request.
    /// A failure keeps the comment and records the reason; it never throws. Safe to repeat: the comment id is the thread's key.
    /// </summary>
    public static async Task<LineComment> MirrorAsync(ProjectScope scope, string commentId, CancellationToken ct)
    {
        var store = new LineCommentStore(scope.DataFolder);
        var comment = store.Get(commentId) ?? throw new NotFoundException($"There is no comment {commentId}.");
        var mirror = scope.Options.LineMirror;
        var config = scope.Settings.Read().Config;
        if (mirror is null || !mirror.Handles(config))
        {
            return comment;
        }

        var run = scope.Runs.Get(comment.RunId);
        if (run is null || PullRequestOf(run) is not { } pullRequestId)
        {
            return comment;
        }

        try
        {
            await mirror.PostAsync(config, scope.Project.RepositoryFolder, pullRequestId, comment, ct).ConfigureAwait(false);
            return store.SetMirror(commentId, "sent", null, pullRequestId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return store.SetMirror(commentId, "failed", ex.Message, pullRequestId);
        }
    }

    private static readonly object ReworkGate = new();

    /// <summary>
    /// Starts one rework run of the task with the confirmed comments as its instruction. Needs the person's confirm and the ids the
    /// dialog listed. Refused (409) while a run of the task is active or when a listed comment is already in a rework run.
    /// </summary>
    public static JobRecord StartRework(ProjectScope scope, WebUiOptions options, string taskId, ReworkBody body)
    {
        if (!ProjectPaths.IsValidId(taskId))
        {
            throw new ArgumentException(ProjectPaths.InvalidIdMessage(taskId));
        }

        if (body.Confirm != true || body.CommentIds is not { Count: > 0 })
        {
            throw new ArgumentException("A rework run starts only after you confirm the listed comments.");
        }

        lock (ReworkGate)
        {
            var store = new LineCommentStore(scope.DataFolder);
            var chosen = new List<LineComment>();
            foreach (var id in body.CommentIds.Distinct(StringComparer.Ordinal))
            {
                var comment = store.Get(id);
                if (comment is null || comment.TaskId != taskId)
                {
                    throw new NotFoundException($"There is no comment {id} on task {taskId}.");
                }

                if (comment.ReworkJobId is { } sent)
                {
                    throw new ConflictException($"The comment on {comment.File}:{comment.Line} is already in rework run {sent}.");
                }

                chosen.Add(comment);
            }

            if (scope.Jobs.List().FirstOrDefault(j => j.IsActive && string.Equals(j.WorkItemId, taskId, StringComparison.Ordinal)) is { } busy)
            {
                throw new ConflictException($"A {busy.Kind} job is already running on task {taskId}. Wait for it to end.");
            }

            TaskOperations.RequireIdle(scope);
            var folder = ProjectPaths.RunFolder(scope.Project.RepositoryFolder, taskId, scope.DataFolder);
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, ReworkFileName);
            File.WriteAllText(file, LineCommentStore.Instruction(chosen.OrderBy(c => c.CreatedAt)));
            var job = scope.Jobs.Start(
                taskId,
                options.Launcher,
                options.Program.File,
                jobId => [.. options.Program.Arguments, "implement", taskId, "--job", jobId, "--rework-file", file, "--project", scope.Project.Key, "--workspace", scope.Workspace.Root],
                JobDefaults.WorkingDirectory(scope.Workspace));
            store.MarkSent(chosen.Select(c => c.Id), job.Id);
            return job;
        }
    }

    public const string ReworkFileName = "rework-instruction.md";

    private static readonly System.Text.RegularExpressions.Regex PullRequestUrl =
        new(@"/pullrequest/(\d+)", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
}
