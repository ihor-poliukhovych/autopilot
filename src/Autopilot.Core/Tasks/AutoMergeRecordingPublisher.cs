using Autopilot.Core.Pool;
using Autopilot.Core.PullRequests;

namespace Autopilot.Core.Tasks;

/// <summary>
/// Stores the auto-merge decision of the final publish result (ADR 0235) and notes it in the task's history. It wraps the
/// composed publisher (local, then GitHub), because only that result carries the decision. Before the publish it marks the start
/// on a stored "on" decision, so that the guard does not take the publisher's own switch-off for the end of auto-merge
/// (ADR 0306, 0311). A decision that cannot be stored never fails the publish: the pull request is there.
/// </summary>
public sealed class AutoMergeRecordingPublisher(IPublisher inner, LocalTaskService tasks, TimeProvider? clock = null, TimeSpan? lockWait = null) : IPublisher
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct)
    {
        var id = request.WorkItem.Id;
        var store = new AutoMergeStore(tasks.Workspace.ProjectFolder(tasks.ProjectKey), lockWait);
        try
        {
            if (store.Get(id) is { On: true } before)
            {
                store.Replace(id, before, before with { PublishStartedAt = _clock.GetUtcNow() });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The publish goes on; storing its decision below says it when the file still cannot be written.
        }

        var result = await inner.PublishAsync(request, ct).ConfigureAwait(false);
        if (!result.Succeeded || result.AutoMerge is not { } autoMerge)
        {
            return result;
        }

        var summary = autoMerge.Unconfirmed ? "Auto-merge may be on." : autoMerge.On ? "Auto-merge on." : "Auto-merge off for this change.";
        var detail = autoMerge.Reason;
        try
        {
            store.Set(id, autoMerge with { DecidedAt = _clock.GetUtcNow(), PullRequest = AutoMergeDecision.NumberOf(result.Location) });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            summary = "The auto-merge decision could not be stored.";
            detail = $"{autoMerge.Reason}. The guard does not know this decision; check auto-merge of {result.Location}. {ex.Message}";
            Signal(id, autoMerge, detail);
        }

        if (LocalTaskService.TryParseNumber(id, out var number) && tasks.Get(number) is not null)
        {
            tasks.AppendHistory(number, LocalTaskService.HistoryKind.Draft, summary, detail);
        }

        return result;
    }

    /// <summary>
    /// A decision the guard does not know is a task signal, not only a line in the history (ADR 0311). Writing it never fails the
    /// publish. An older stored "on" decision of the task stays. It is bound to its own pull request and commit, so the guard
    /// switches off the auto-merge of this publish when its head or pull request is another one: the safe side.
    /// </summary>
    private void Signal(string taskId, AutoMergeDecision decision, string detail)
    {
        try
        {
            var events = new PoolRunEventStore(tasks.Workspace, tasks.ProjectKey);
            var now = _clock.GetUtcNow();
            events.Append(events.LatestRunId() ?? "publish", PoolRunEvent.TaskSignal, now, taskId,
                new TaskSignal(taskId, TaskSignalKinds.AutoMergeNotStored, TaskSignalKinds.VerdictOf(TaskSignalKinds.AutoMergeNotStored), decision.JudgedCommit, [detail], [], now).ToDetail());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The history line below still says it.
        }
    }
}
